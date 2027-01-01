using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace gtmm.Services;

public enum ProtonOverrideOutcome
{
    Updated,
    AlreadyConfigured,
    PrefixNotFound,
    PrefixInUse
}

public sealed record ProtonOverrideResult(ProtonOverrideOutcome Outcome, string Message);

public static class ProtonDllOverrideService
{
    private const string AppId = SteamDetectorService.GorillaTagAppId;
    private const string SectionHeader = "[Software\\\\Wine\\\\DllOverrides]";
    private const string OverrideLine = "\"winhttp\"=\"native,builtin\"";

    public static string? FindProtonUserReg(string? gameDirectory)
    {
        foreach (string library in SteamDetectorService.FindAllSteamLibraries())
        {
            string candidate = Path.Combine(library, "steamapps", "compatdata", AppId, "pfx", "user.reg");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    public static ProtonOverrideResult EnsureWinHttpOverride(string? gameDirectory)
    {
        string? userReg = FindProtonUserReg(gameDirectory);
        if (userReg == null)
        {
            return new ProtonOverrideResult(
                ProtonOverrideOutcome.PrefixNotFound,
                "Launch Gorilla Tag once through Steam/Proton to create its prefix, then reopen GTMM.");
        }

        if (IsGameRunning())
        {
            return new ProtonOverrideResult(
                ProtonOverrideOutcome.PrefixInUse,
                "Close Gorilla Tag completely before GTMM updates Proton's BepInEx DLL override.");
        }

        string original = File.ReadAllText(userReg);
        string updated = ApplyOverride(original);
        if (string.Equals(original, updated, StringComparison.Ordinal))
        {
            return new ProtonOverrideResult(
                ProtonOverrideOutcome.AlreadyConfigured,
                "Proton is already configured to load BepInEx.");
        }

        WriteAtomically(userReg, updated);
        return new ProtonOverrideResult(
            ProtonOverrideOutcome.Updated,
            "Configured Proton to load BepInEx. Restart Gorilla Tag if it is already open.");
    }

    private static string ApplyOverride(string contents)
    {
        string[] lines = contents.Replace("\r\n", "\n").Split('\n');
        int sectionIndex = Array.FindIndex(lines, line =>
            line.TrimStart().StartsWith(SectionHeader, StringComparison.OrdinalIgnoreCase));

        if (sectionIndex < 0)
        {
            string prefix = contents.TrimEnd();
            return prefix + "\n\n" + SectionHeader + "  \"" +
                   DateTimeOffset.UtcNow.ToUnixTimeSeconds() + "\"\n" + OverrideLine + "\n";
        }

        int sectionEnd = lines.Length;
        for (int i = sectionIndex + 1; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("[", StringComparison.Ordinal))
            {
                sectionEnd = i;
                break;
            }
        }

        for (int i = sectionIndex + 1; i < sectionEnd; i++)
        {
            if (Regex.IsMatch(lines[i], @"^\s*\"winhttp\"\s*=", RegexOptions.IgnoreCase))
            {
                if (lines[i].Trim().Equals(OverrideLine, StringComparison.OrdinalIgnoreCase))
                    return contents;
                lines[i] = OverrideLine;
                return string.Join("\n", lines);
            }
        }

        var result = lines.ToList();
        result.Insert(sectionEnd, OverrideLine);
        return string.Join("\n", result);
    }

    private static bool IsGameRunning()
    {
        foreach (string processName in new[] { "Gorilla Tag", "GorillaTag", "Gorilla Tag.x86_64", "GorillaTag.x86_64" })
        {
            Process[] processes = Process.GetProcessesByName(processName);
            try
            {
                if (processes.Length > 0)
                    return true;
            }
            finally
            {
                foreach (Process process in processes)
                    process.Dispose();
            }
        }
        return false;
    }

    private static void WriteAtomically(string path, string contents)
    {
        string directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Could not locate the Proton prefix directory.");
        string tempPath = Path.Combine(directory, $".user-reg-{Guid.NewGuid():N}.tmp");
        UnixFileMode? mode = OperatingSystem.IsLinux() ? File.GetUnixFileMode(path) : null;
        try
        {
            File.WriteAllText(tempPath, contents, new UTF8Encoding(false));
            if (mode.HasValue)
                File.SetUnixFileMode(tempPath, mode.Value);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }
}
