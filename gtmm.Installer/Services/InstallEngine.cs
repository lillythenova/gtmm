using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace gtmm.Installer.Services;

public sealed record InstallOptions(
    string InstallDirectory,
    bool CreateStartMenuShortcut,
    bool CreateDesktopShortcut,
    bool RegisterInRegistry = true,
    string? StartMenuShortcutPathOverride = null,
    string? DesktopShortcutPathOverride = null);

public sealed record InstallProgress(double Percent, string Status);

public sealed record InstallResult(
    string InstalledExecutablePath,
    string UninstallerPath,
    IReadOnlyList<string> CreatedShortcuts);

public sealed class InstallEngine
{
    public const string GtmmPayloadResourceName = "GtmmPayload.gz";
    public const string UninstallPayloadResourceName = "UninstallPayload.exe";
    private const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\GTMM";

    public static string InstallerVersion { get; } =
        typeof(InstallEngine).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion?.TrimStart('v', 'V')
        ?? typeof(InstallEngine).Assembly.GetName().Version?.ToString(3)
        ?? "1.0.0";

    public static string GetDefaultInstallDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(UninstallRegistrySubKey);
                if (key?.GetValue("InstallLocation") is string existing &&
                    !string.IsNullOrWhiteSpace(existing))
                {
                    return Path.GetFullPath(existing);
                }
            }
            catch { }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Programs", "GTMM");
    }

    public static string ResolvePickedFolderPath(string selectedFolder)
    {
        if (string.IsNullOrWhiteSpace(selectedFolder))
        {
            return "";
        }

        string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedFolder.Trim()));
        string leaf = Path.GetFileName(trimmed);
        if (leaf.Equals("GTMM", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (Directory.Exists(trimmed))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(trimmed).Any())
                {
                    return Path.Combine(trimmed, "GTMM");
                }
            }
            catch { }
        }

        return trimmed;
    }

    public static bool HasEmbeddedPayload()
    {
        return typeof(InstallEngine).Assembly.GetManifestResourceInfo(GtmmPayloadResourceName) != null;
    }

    public async Task<InstallResult> InstallAsync(
        InstallOptions options,
        IProgress<InstallProgress>? progress = null,
        Stream? compressedPayloadOverride = null)
    {
        if (string.IsNullOrWhiteSpace(options.InstallDirectory))
        {
            throw new InvalidOperationException("Choose an installation folder first.");
        }

        string rawInstallDir = options.InstallDirectory.Trim();
        if (!Path.IsPathFullyQualified(rawInstallDir))
        {
            throw new InvalidOperationException("Installation folder must be a full path (for example C:\\Users\\...\\GTMM).");
        }

        Stream? payloadStream = compressedPayloadOverride
            ?? typeof(InstallEngine).Assembly.GetManifestResourceStream(GtmmPayloadResourceName);
        if (payloadStream == null)
        {
            throw new InvalidOperationException(
                "No GTMM payload is embedded in this development build. Build via build.py or build_windows.bat to bundle gtmm.exe.");
        }

        string installDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawInstallDir));
        string targetExePath = Path.Combine(installDir, "gtmm.exe");
        string uninstallerPath = Path.Combine(installDir, "Uninstall.exe");
        string manifestPath = Path.Combine(installDir, "install-manifest.txt");

        bool ownsPayloadStream = compressedPayloadOverride == null;
        string tempExePath = Path.Combine(installDir, $".gtmm-install-{Guid.NewGuid():N}.tmp");
        try
        {
            progress?.Report(new InstallProgress(5, "Checking install folder..."));
            EnsureDirectoryWritable(installDir);

            progress?.Report(new InstallProgress(10, "Checking running GTMM processes..."));
            EnsureTargetNotRunning(targetExePath);

            progress?.Report(new InstallProgress(15, "Extracting GTMM..."));
            long totalCompressedBytes = payloadStream.CanSeek ? Math.Max(payloadStream.Length, 1) : -1;

            await using (var gzip = new GZipStream(payloadStream, CompressionMode.Decompress, leaveOpen: !ownsPayloadStream))
            await using (var output = new FileStream(tempExePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await gzip.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    await output.WriteAsync(buffer, 0, read);
                    if (totalCompressedBytes > 0)
                    {
                        double ratio = Math.Clamp((double)payloadStream.Position / totalCompressedBytes, 0.0, 1.0);
                        progress?.Report(new InstallProgress(15 + (ratio * 65), "Extracting GTMM..."));
                    }
                }
            }

            if (new FileInfo(tempExePath).Length == 0)
            {
                throw new InvalidDataException("Extracted GTMM executable was empty.");
            }

            await MoveFileWithRetryAsync(tempExePath, targetExePath);
        }
        catch
        {
            try
            {
                if (File.Exists(tempExePath))
                {
                    File.Delete(tempExePath);
                }
            }
            catch { }

            throw;
        }
        finally
        {
            if (ownsPayloadStream)
            {
                await payloadStream.DisposeAsync();
            }
        }

        progress?.Report(new InstallProgress(85, "Writing uninstaller..."));
        await ExtractUninstallerAsync(uninstallerPath);

        var createdShortcuts = new List<string>();
        progress?.Report(new InstallProgress(90, "Creating shortcuts..."));
        if (OperatingSystem.IsWindows())
        {
            if (options.CreateStartMenuShortcut)
            {
                string startMenuPath = options.StartMenuShortcutPathOverride ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                    "GTMM.lnk");
                ShortcutHelper.CreateShortcut(
                    startMenuPath,
                    targetExePath,
                    installDir,
                    "Gorilla Tag Mod Manager (GTMM)");
                createdShortcuts.Add(Path.GetFullPath(startMenuPath));
            }

            if (options.CreateDesktopShortcut)
            {
                string desktopPath = options.DesktopShortcutPathOverride ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "GTMM.lnk");
                ShortcutHelper.CreateShortcut(
                    desktopPath,
                    targetExePath,
                    installDir,
                    "Gorilla Tag Mod Manager (GTMM)");
                createdShortcuts.Add(Path.GetFullPath(desktopPath));
            }
        }

        var manifestShortcuts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(manifestPath))
        {
            try
            {
                foreach (string existingLine in await File.ReadAllLinesAsync(manifestPath))
                {
                    string trimmedLine = existingLine.Trim();
                    if (trimmedLine.Length > 0 && File.Exists(trimmedLine))
                    {
                        manifestShortcuts.Add(trimmedLine);
                    }
                }
            }
            catch { }
        }
        foreach (string shortcut in createdShortcuts)
        {
            manifestShortcuts.Add(shortcut);
        }
        await File.WriteAllLinesAsync(manifestPath, manifestShortcuts, new UTF8Encoding(false));

        if (options.RegisterInRegistry && OperatingSystem.IsWindows())
        {
            progress?.Report(new InstallProgress(96, "Registering in Windows Apps..."));
            RegisterUninstallEntry(installDir, targetExePath, uninstallerPath);
        }

        progress?.Report(new InstallProgress(100, "Installation complete!"));
        return new InstallResult(targetExePath, uninstallerPath, createdShortcuts);
    }

    private static async Task MoveFileWithRetryAsync(string sourcePath, string destinationPath)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 9)
            {
                await Task.Delay(200);
            }
        }
    }

    private static void EnsureDirectoryWritable(string installDir)
    {
        try
        {
            Directory.CreateDirectory(installDir);
            string probePath = Path.Combine(installDir, $".gtmm-write-probe-{Guid.NewGuid():N}");
            try
            {
                using (File.Create(probePath)) { }
            }
            finally
            {
                if (File.Exists(probePath))
                {
                    File.Delete(probePath);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException(
                $"Cannot write to '{installDir}'. Choose a folder you have permission to write to.", ex);
        }
    }

    private static void EnsureTargetNotRunning(string targetExePath)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(targetExePath))
        {
            return;
        }

        string fullTarget = Path.GetFullPath(targetExePath);
        foreach (Process proc in Process.GetProcessesByName("gtmm"))
        {
            try
            {
                string? procPath = null;
                try
                {
                    procPath = proc.MainModule?.FileName;
                }
                catch { }

                if (string.IsNullOrWhiteSpace(procPath) ||
                    !Path.GetFullPath(procPath).Equals(fullTarget, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    proc.CloseMainWindow();
                }
                catch { }

                if (!proc.WaitForExit(3000))
                {
                    throw new IOException(
                        "GTMM is currently running from that folder. Please close GTMM and try again.");
                }
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    private static async Task ExtractUninstallerAsync(string uninstallerPath)
    {
        await using Stream? stream = typeof(InstallEngine).Assembly
            .GetManifestResourceStream(UninstallPayloadResourceName);
        if (stream == null)
        {
            throw new InvalidOperationException("Embedded Uninstall.exe resource is missing from the installer build.");
        }

        string tempPath = uninstallerPath + ".tmp";
        try
        {
            await using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.CopyToAsync(output);
            }

            File.Move(tempPath, uninstallerPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch { }

            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RegisterUninstallEntry(string installDir, string targetExePath, string uninstallerPath)
    {
        long sizeKb = 0;
        try
        {
            if (File.Exists(targetExePath)) sizeKb += new FileInfo(targetExePath).Length / 1024;
            if (File.Exists(uninstallerPath)) sizeKb += new FileInfo(uninstallerPath).Length / 1024;
        }
        catch { }

        using RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallRegistrySubKey);
        key.SetValue("DisplayName", "Gorilla Tag Mod Manager (GTMM)");
        key.SetValue("DisplayVersion", InstallerVersion);
        key.SetValue("Publisher", "lillythenova");
        key.SetValue("InstallLocation", installDir);
        key.SetValue("DisplayIcon", $"{targetExePath},0");
        key.SetValue("UninstallString", $"\"{uninstallerPath}\"");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        if (sizeKb > 0)
        {
            key.SetValue("EstimatedSize", (int)Math.Min(sizeKb, int.MaxValue), RegistryValueKind.DWord);
        }
    }
}
