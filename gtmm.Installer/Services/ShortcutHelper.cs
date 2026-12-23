using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

namespace gtmm.Installer.Services;

public static class ShortcutHelper
{
    [SupportedOSPlatform("windows")]
    public static void CreateShortcut(
        string shortcutPath,
        string targetPath,
        string workingDirectory,
        string description)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Shortcuts are only supported on Windows.");
        }

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            CreateShortcutOnStaThread(shortcutPath, targetPath, workingDirectory, description);
            return;
        }

        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                CreateShortcutOnStaThread(shortcutPath, targetPath, workingDirectory, description);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error != null)
        {
            throw new InvalidOperationException($"Failed to create shortcut '{shortcutPath}': {error.Message}", error);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CreateShortcutOnStaThread(
        string shortcutPath,
        string targetPath,
        string workingDirectory,
        string description)
    {
        string fullShortcutPath = Path.GetFullPath(shortcutPath);
        string? parentDir = Path.GetDirectoryName(fullShortcutPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        Type shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("Windows Script Host Shell COM object is unavailable.");
        object shell = Activator.CreateInstance(shellType)
            ?? throw new InvalidOperationException("Failed to create WScript.Shell COM object.");
        object? shortcut = null;

        try
        {
            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                binder: null,
                target: shell,
                args: new object[] { fullShortcutPath });
            if (shortcut == null)
            {
                throw new InvalidOperationException("CreateShortcut returned null.");
            }

            Type shortcutType = shortcut.GetType();
            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDirectory });
            shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
            shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { $"{targetPath},0" });
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
        finally
        {
            if (shortcut != null && Marshal.IsComObject(shortcut))
            {
                Marshal.FinalReleaseComObject(shortcut);
            }
            if (Marshal.IsComObject(shell))
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
    }
}
