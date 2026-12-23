using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace gtmm.Services;

public sealed record ManagerUpdateInfo(string Version, string ReleaseUrl, GithubReleaseAsset? Asset);

public sealed class ManagerUpdateService
{
    private const string Repository = "lillythenova/gtmm";
    private const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\GTMM";
    private static readonly HttpClient HttpClient = CreateHttpClient();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    public string CurrentVersion { get; } =
        typeof(ManagerUpdateService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GTMM", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        return client;
    }

    public async Task<ManagerUpdateInfo?> CheckForUpdateAsync()
    {
        var github = new GitHubReleaseService();
        string latestTag;
        try
        {
            latestTag = await github.GetLatestReleaseTagAsync(Repository);
        }
        catch
        {
            var fallbackRelease = await github.GetLatestReleaseAsync(Repository);
            if (!IsNewerVersion(CurrentVersion, fallbackRelease.TagName))
            {
                return null;
            }
            return new ManagerUpdateInfo(
                fallbackRelease.TagName.TrimStart('v', 'V'),
                fallbackRelease.HtmlUrl,
                GetPlatformAsset(fallbackRelease));
        }

        if (!IsNewerVersion(CurrentVersion, latestTag))
        {
            return null;
        }

        string releaseUrl = $"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(latestTag)}";
        try
        {
            var release = await github.GetLatestReleaseAsync(Repository);
            if (!IsNewerVersion(CurrentVersion, release.TagName))
            {
                return null;
            }
            GithubReleaseAsset? asset = GetPlatformAsset(release);
            return new ManagerUpdateInfo(
                release.TagName.TrimStart('v', 'V'),
                string.IsNullOrWhiteSpace(release.HtmlUrl) ? releaseUrl : release.HtmlUrl,
                asset);
        }
        catch
        {
            string? expectedAssetName = GetExpectedPlatformAssetName();
            GithubReleaseAsset? directAsset = expectedAssetName == null
                ? null
                : new GithubReleaseAsset(
                    expectedAssetName,
                    GitHubReleaseService.BuildReleaseAssetDownloadUrl(Repository, latestTag, expectedAssetName),
                    0);
            return new ManagerUpdateInfo(latestTag.TrimStart('v', 'V'), releaseUrl, directAsset);
        }
    }

    public async Task DownloadAndRestartAsync(GithubReleaseAsset asset, string? targetVersion = null)
    {
        string targetPath = GetInstallPath();
        EnsureInstallDirectoryIsWritable(targetPath);

        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            $"gtmm-update-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(
                tempDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        string downloadFileName = OperatingSystem.IsWindows() ? "gtmm-update.exe" : "gtmm-update";
        string downloadPath = Path.Combine(tempDirectory, downloadFileName);
        bool updaterStarted = false;

        try
        {
            long expectedLength = asset.Size;
            using (var response = await HttpClient.GetAsync(
                       asset.DownloadUrl,
                       HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                if (expectedLength <= 0 && response.Content.Headers.ContentLength is long headerLength && headerLength > 0)
                {
                    expectedLength = headerLength;
                }
                await using var output = new FileStream(
                    downloadPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None);
                await response.Content.CopyToAsync(output);
            }

            var downloadedFile = new FileInfo(downloadPath);
            if (downloadedFile.Length == 0 ||
                (expectedLength > 0 && downloadedFile.Length != expectedLength))
            {
                throw new InvalidDataException("The downloaded GTMM update is incomplete.");
            }

            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            {
                throw new PlatformNotSupportedException(
                    "GTMM updates are only available on Windows and Linux.");
            }

            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(
                    downloadPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = downloadPath,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.Environment.Remove("APPIMAGE");
            startInfo.ArgumentList.Add("--apply-update");
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
            startInfo.ArgumentList.Add(targetPath);
            startInfo.ArgumentList.Add(targetVersion ?? "");

            if (Process.Start(startInfo) == null)
            {
                throw new InvalidOperationException("Could not start the downloaded GTMM updater.");
            }
            updaterStarted = true;
        }
        finally
        {
            if (!updaterStarted && Directory.Exists(tempDirectory))
            {
                try
                {
                    Directory.Delete(tempDirectory, recursive: true);
                }
                catch { }
            }
        }
    }

    public static int ApplyPendingUpdate(
        int parentPid,
        string targetPath,
        string? newVersion,
        string? sourceExecutableOverride = null,
        bool launchTarget = true)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                Console.Error.WriteLine("Update target path was empty.");
                return 1;
            }

            if (parentPid > 0)
            {
                try
                {
                    using var parentProcess = Process.GetProcessById(parentPid);
                    parentProcess.WaitForExit(30_000);
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }

            string fullTargetPath = Path.GetFullPath(targetPath);
            string? sourcePath = sourceExecutableOverride;
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                if (OperatingSystem.IsLinux())
                {
                    string? appImagePath = Environment.GetEnvironmentVariable("APPIMAGE");
                    if (!string.IsNullOrWhiteSpace(appImagePath) &&
                        File.Exists(appImagePath) &&
                        !string.Equals(Path.GetFullPath(appImagePath), fullTargetPath, StringComparison.Ordinal))
                    {
                        sourcePath = appImagePath;
                    }
                }
                sourcePath ??= Environment.ProcessPath;
            }

            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                HandleApplyUpdateFailure("Could not locate downloaded GTMM update executable.", fullTargetPath, launchTarget);
                return 1;
            }

            string fullSourcePath = Path.GetFullPath(sourcePath);
            StringComparison pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (string.Equals(fullSourcePath, fullTargetPath, pathComparison))
            {
                HandleApplyUpdateFailure("Update source and target executable paths are identical.", fullTargetPath, launchTarget);
                return 1;
            }

            string stagedPath = $"{fullTargetPath}.gtmm-update-{Environment.ProcessId}";
            UnixFileMode? targetUnixMode = null;
            if (OperatingSystem.IsLinux() && File.Exists(fullTargetPath))
            {
                try
                {
                    targetUnixMode = File.GetUnixFileMode(fullTargetPath);
                }
                catch { }
            }

            File.Copy(fullSourcePath, stagedPath, overwrite: true);
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(
                    stagedPath,
                    targetUnixMode ?? (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                       UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                       UnixFileMode.OtherRead | UnixFileMode.OtherExecute));
            }

            Exception? lastMoveError = null;
            bool moved = false;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    File.Move(stagedPath, fullTargetPath, overwrite: true);
                    moved = true;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lastMoveError = ex;
                    Thread.Sleep(250);
                }
            }

            if (!moved)
            {
                try
                {
                    if (File.Exists(stagedPath))
                    {
                        File.Delete(stagedPath);
                    }
                }
                catch { }

                HandleApplyUpdateFailure(
                    $"Failed to replace GTMM executable: {lastMoveError?.Message}",
                    fullTargetPath,
                    launchTarget);
                return 1;
            }

            TryUpdateUninstallRegistryVersion(fullTargetPath, newVersion);

            if (launchTarget)
            {
                var restartInfo = new ProcessStartInfo
                {
                    FileName = fullTargetPath,
                    UseShellExecute = false
                };
                string? sourceDir = Path.GetDirectoryName(fullSourcePath);
                if (!string.IsNullOrWhiteSpace(sourceDir))
                {
                    restartInfo.ArgumentList.Add("--cleanup-update");
                    restartInfo.ArgumentList.Add(sourceDir);
                }

                Process.Start(restartInfo);
            }

            return 0;
        }
        catch (Exception ex)
        {
            string? fallbackTarget = string.IsNullOrWhiteSpace(targetPath) ? null : Path.GetFullPath(targetPath);
            HandleApplyUpdateFailure($"Failed to apply GTMM update: {ex.Message}", fallbackTarget, launchTarget);
            return 1;
        }
    }

    private static void HandleApplyUpdateFailure(string message, string? existingTargetPath, bool interactive)
    {
        Console.Error.WriteLine(message);
        if (!interactive)
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                const uint MbIconError = 0x10;
                MessageBoxW(
                    IntPtr.Zero,
                    "GTMM could not finish installing the update.\n\n" + message,
                    "GTMM Update Failed",
                    MbIconError);
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(existingTargetPath) && File.Exists(existingTargetPath))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = existingTargetPath,
                    UseShellExecute = false
                });
            }
            catch { }
        }
    }

    public static void CleanupUpdateDirectory(string tempDirectory)
    {
        if (string.IsNullOrWhiteSpace(tempDirectory))
        {
            return;
        }

        try
        {
            string tempRoot = Path.GetFullPath(Path.GetTempPath())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullTarget = Path.GetFullPath(tempDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? parent = Path.GetDirectoryName(fullTarget)?
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string folderName = Path.GetFileName(fullTarget);

            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!string.Equals(parent, tempRoot, comparison) ||
                !folderName.StartsWith("gtmm-update-", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (!Directory.Exists(fullTarget))
                {
                    return;
                }

                try
                {
                    Directory.Delete(fullTarget, recursive: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(250);
                }
            }
        }
        catch { }
    }

    public static bool IsSupportedReleaseExecutablePath(
        string? path,
        bool isWindows,
        bool isAppImage,
        Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string trimmed = path.Trim();
        int lastSep = trimmed.LastIndexOfAny(new[] { '/', '\\' });
        string fileName = lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
        string directory = lastSep >= 0 ? trimmed[..lastSep] : "";

        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        if (fileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (isWindows)
        {
            if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        else if (isAppImage)
        {
            if (!fileName.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!fileExists(trimmed))
        {
            return false;
        }

        if (!isAppImage && !string.IsNullOrWhiteSpace(directory))
        {
            char sep = trimmed.Contains('\\') ? '\\' : '/';
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string gtmmDeps = $"{directory}{sep}gtmm.deps.json";
            string stemDeps = $"{directory}{sep}{stem}.deps.json";
            if (fileExists(gtmmDeps) || fileExists(stemDeps))
            {
                return false;
            }
        }

        return true;
    }

    private static void TryUpdateUninstallRegistryVersion(string targetPath, string? newVersion)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(newVersion))
        {
            return;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegistrySubKey, writable: true);
            if (key?.GetValue("InstallLocation") is not string installLocation ||
                string.IsNullOrWhiteSpace(installLocation))
            {
                return;
            }

            string? targetDir = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrWhiteSpace(targetDir))
            {
                return;
            }

            string normalizedInstall = Path.GetFullPath(installLocation)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normalizedTarget = Path.GetFullPath(targetDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (normalizedInstall.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue("DisplayVersion", newVersion.Trim().TrimStart('v', 'V'));
            }
        }
        catch { }
    }

    private static string? GetExpectedPlatformAssetName()
    {
        if (OperatingSystem.IsWindows())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "GTMM-win-x64.exe",
                Architecture.Arm64 => "GTMM-win-arm64.exe",
                _ => null
            };
        }
        if (OperatingSystem.IsLinux())
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPIMAGE")) &&
                RuntimeInformation.ProcessArchitecture == Architecture.X64)
            {
                return "GTMM-linux-x86_64.AppImage";
            }

            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "GTMM-linux-x64",
                Architecture.Arm64 => "GTMM-linux-arm64",
                _ => null
            };
        }

        return null;
    }

    private static GithubReleaseAsset? GetPlatformAsset(GithubReleaseInfo release)
    {
        string? assetName = GetExpectedPlatformAssetName();
        return assetName == null
            ? null
            : release.Assets.FirstOrDefault(asset =>
                asset.Name.Equals(assetName, StringComparison.OrdinalIgnoreCase));
    }

    private static string GetInstallPath()
    {
        string? path = null;
        bool isAppImage = false;
        if (OperatingSystem.IsLinux())
        {
            string? appImagePath = Environment.GetEnvironmentVariable("APPIMAGE");
            if (!string.IsNullOrWhiteSpace(appImagePath))
            {
                path = appImagePath;
                isAppImage = true;
            }
        }

        path ??= Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Could not determine the current GTMM executable path.");
        }

        path = Path.GetFullPath(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("The current GTMM executable could not be found.", path);
        }

        if (!IsSupportedReleaseExecutablePath(path, OperatingSystem.IsWindows(), isAppImage, File.Exists))
        {
            throw new InvalidOperationException(
                "Automatic updates are available only for single-file GTMM release executables.");
        }

        return path;
    }

    private static void EnsureInstallDirectoryIsWritable(string targetPath)
    {
        string directory = Path.GetDirectoryName(targetPath)
            ?? throw new InvalidOperationException("Could not determine the GTMM install directory.");
        string probePath = Path.Combine(directory, $".gtmm-update-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probePath))
            {
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException(
                "GTMM cannot update itself because its install folder is not writable.", ex);
        }
        finally
        {
            if (File.Exists(probePath))
            {
                File.Delete(probePath);
            }
        }
    }

    private static bool IsNewerVersion(string currentVersion, string releaseVersion)
    {
        if (!TryParseVersion(currentVersion, out var current) ||
            !TryParseVersion(releaseVersion, out var release))
        {
            return false;
        }

        for (int i = 0; i < Math.Max(current.Core.Length, release.Core.Length); i++)
        {
            int currentPart = i < current.Core.Length ? current.Core[i] : 0;
            int releasePart = i < release.Core.Length ? release.Core[i] : 0;
            if (releasePart != currentPart)
            {
                return releasePart > currentPart;
            }
        }

        if (current.PreRelease.Length == 0 || release.PreRelease.Length == 0)
        {
            return current.PreRelease.Length > 0 && release.PreRelease.Length == 0;
        }

        for (int i = 0; i < Math.Max(current.PreRelease.Length, release.PreRelease.Length); i++)
        {
            if (i >= current.PreRelease.Length)
            {
                return false;
            }
            if (i >= release.PreRelease.Length)
            {
                return true;
            }

            string currentPart = current.PreRelease[i];
            string releasePart = release.PreRelease[i];
            bool currentIsNumeric = int.TryParse(currentPart, out int currentNumber);
            bool releaseIsNumeric = int.TryParse(releasePart, out int releaseNumber);
            if (currentIsNumeric && releaseIsNumeric && currentNumber != releaseNumber)
            {
                return releaseNumber > currentNumber;
            }
            if (currentIsNumeric != releaseIsNumeric)
            {
                return !releaseIsNumeric;
            }

            int comparison = string.Compare(
                releasePart,
                currentPart,
                StringComparison.OrdinalIgnoreCase);
            if (comparison != 0)
            {
                return comparison > 0;
            }
        }

        return false;
    }

    private static bool TryParseVersion(string value, out ParsedVersion parsed)
    {
        parsed = default;
        string normalized = value.Trim().TrimStart('v', 'V');
        int metadataIndex = normalized.IndexOf('+');
        if (metadataIndex >= 0)
        {
            normalized = normalized[..metadataIndex];
        }

        string[] versionParts = normalized.Split('-', 2);
        string[] coreParts = versionParts[0].Split('.');
        if (coreParts.Length == 0 ||
            coreParts.Any(part => !int.TryParse(part, out int number) || number < 0))
        {
            return false;
        }

        parsed = new ParsedVersion(
            coreParts.Select(int.Parse).ToArray(),
            versionParts.Length == 2 ? versionParts[1].Split('.') : Array.Empty<string>());
        return true;
    }

    private readonly record struct ParsedVersion(int[] Core, string[] PreRelease);
}
