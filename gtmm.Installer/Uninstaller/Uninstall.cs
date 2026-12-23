using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace GtmmUninstaller
{
    internal static class Program
    {
        private const string UninstallRegistryParent = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string UninstallKeyName = "GTMM";
        private const int MoveFileDelayUntilReboot = 0x4;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool MoveFileEx(string lpExistingFileName, string lpNewFileName, int dwFlags);

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                bool silent = HasFlag(args, "--silent") || HasFlag(args, "/S");
                bool skipRegistry = HasFlag(args, "--no-registry");

                if (!silent)
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                }

                if (args != null && args.Length >= 3 && string.Equals(args[0], "--remove", StringComparison.OrdinalIgnoreCase))
                {
                    string installDir = args[1];
                    int parentPid;
                    int.TryParse(args[2], out parentPid);

                    if (silent)
                    {
                        string unusedError;
                        return ExecuteUninstall(installDir, parentPid, skipRegistry, null, out unusedError);
                    }

                    using (UninstallProgressForm form = new UninstallProgressForm(installDir, parentPid, skipRegistry))
                    {
                        Application.Run(form);
                        return form.ExitCode;
                    }
                }

                string selfPath = Assembly.GetExecutingAssembly().Location;
                string selfDir = Path.GetDirectoryName(selfPath);
                if (string.IsNullOrEmpty(selfDir))
                {
                    return 1;
                }

                if (!silent)
                {
                    DialogResult confirm = MessageBox.Show(
                        "Uninstall GTMM from:\n" + selfDir + "\n\nThis will remove GTMM, its shortcuts, and its Windows Apps entry.",
                        "Uninstall GTMM",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question);
                    if (confirm != DialogResult.Yes)
                    {
                        return 0;
                    }
                }

                string tempExe = Path.Combine(
                    Path.GetTempPath(),
                    "gtmm-uninstall-" + Guid.NewGuid().ToString("N") + ".exe");
                File.Copy(selfPath, tempExe, true);

                string arguments = string.Format(
                    "--remove {0} {1}{2}{3}",
                    QuoteCommandLineArg(NormalizeDirectoryPreservingRoot(selfDir)),
                    Process.GetCurrentProcess().Id,
                    skipRegistry ? " --no-registry" : "",
                    silent ? " --silent" : "");

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = tempExe;
                psi.Arguments = arguments;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process.Start(psi);
                return 0;
            }
            catch (Exception ex)
            {
                if (!HasFlag(args, "--silent") && !HasFlag(args, "/S"))
                {
                    try
                    {
                        MessageBox.Show(
                            "Could not uninstall GTMM:\n" + ex.Message,
                            "Uninstall GTMM",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Error);
                    }
                    catch { }
                }
                return 1;
            }
        }

        private static string NormalizeDirectoryPreservingRoot(string path)
        {
            string full = Path.GetFullPath(path);
            string root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) &&
                string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                return root;
            }
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static string QuoteCommandLineArg(string value)
        {
            int trailingBackslashes = 0;
            for (int i = value.Length - 1; i >= 0 && value[i] == '\\'; i--)
            {
                trailingBackslashes++;
            }
            string escaped = value.Replace("\"", "\\\"");
            if (trailingBackslashes > 0)
            {
                escaped += new string('\\', trailingBackslashes);
            }
            return "\"" + escaped + "\"";
        }

        private static bool HasFlag(string[] args, string flag)
        {
            if (args == null)
            {
                return false;
            }
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        internal static int ExecuteUninstall(
            string installDir,
            int parentPid,
            bool skipRegistry,
            Action<int, string> reportProgress,
            out string errorMessage)
        {
            errorMessage = null;
            if (string.IsNullOrEmpty(installDir))
            {
                errorMessage = "Install directory was not specified.";
                return 1;
            }

            Report(reportProgress, 10, "Preparing to uninstall GTMM...");

            if (parentPid > 0)
            {
                try
                {
                    using (Process parent = Process.GetProcessById(parentPid))
                    {
                        parent.WaitForExit(10000);
                    }
                }
                catch { }
            }

            string fullInstallDir = NormalizeDirectoryPreservingRoot(installDir);
            string targetExe = Path.Combine(fullInstallDir, "gtmm.exe");

            Report(reportProgress, 25, "Stopping running GTMM instances...");
            StopRunningGtmm(targetExe);

            Report(reportProgress, 45, "Removing GTMM files...");
            bool targetExeRemoved = TryDeleteFileWithRetry(targetExe);
            if (!targetExeRemoved)
            {
                errorMessage = "Could not delete gtmm.exe because it is still in use or access was denied. Close GTMM and try again.";
                ScheduleSelfDelete();
                return 1;
            }

            Report(reportProgress, 65, "Removing shortcuts...");
            string manifestPath = Path.Combine(fullInstallDir, "install-manifest.txt");
            List<string> shortcuts = ReadManifestShortcuts(manifestPath);
            foreach (string shortcutPath in shortcuts)
            {
                if (shortcutPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFileWithRetry(shortcutPath);
                }
            }

            Report(reportProgress, 80, "Cleaning up installer files...");
            TryDeleteFileWithRetry(Path.Combine(fullInstallDir, "Uninstall.exe"));
            TryDeleteFileWithRetry(manifestPath);

            if (Directory.Exists(fullInstallDir))
            {
                try
                {
                    string[] leftovers = Directory.GetFiles(fullInstallDir, "*.gtmm-update-*");
                    foreach (string leftover in leftovers)
                    {
                        TryDeleteFileWithRetry(leftover);
                    }
                    string[] dotLeftovers = Directory.GetFiles(fullInstallDir, ".gtmm-update-*");
                    foreach (string leftover in dotLeftovers)
                    {
                        TryDeleteFileWithRetry(leftover);
                    }
                }
                catch { }

                TryDeleteDirectoryIfEmpty(fullInstallDir);
            }

            if (!skipRegistry)
            {
                Report(reportProgress, 92, "Removing Windows Apps entry...");
                TryDeleteMatchingUninstallRegistryEntry(fullInstallDir);
            }

            ScheduleSelfDelete();
            Report(reportProgress, 100, "GTMM has been uninstalled.");
            return 0;
        }

        private static void TryDeleteMatchingUninstallRegistryEntry(string fullInstallDir)
        {
            try
            {
                using (RegistryKey parentKey = Registry.CurrentUser.OpenSubKey(UninstallRegistryParent, true))
                {
                    if (parentKey == null)
                    {
                        return;
                    }

                    bool shouldDelete = true;
                    using (RegistryKey subKey = parentKey.OpenSubKey(UninstallKeyName, false))
                    {
                        if (subKey == null)
                        {
                            return;
                        }

                        string registeredDir = subKey.GetValue("InstallLocation") as string;
                        if (!string.IsNullOrEmpty(registeredDir))
                        {
                            string normalizedRegistered = NormalizeDirectoryPreservingRoot(registeredDir);
                            shouldDelete = string.Equals(normalizedRegistered, fullInstallDir, StringComparison.OrdinalIgnoreCase);
                        }
                    }

                    if (shouldDelete)
                    {
                        parentKey.DeleteSubKeyTree(UninstallKeyName, false);
                    }
                }
            }
            catch { }
        }

        private static void ScheduleSelfDelete()
        {
            try
            {
                string selfPath = Assembly.GetExecutingAssembly().Location;
                if (!string.IsNullOrEmpty(selfPath) && File.Exists(selfPath))
                {
                    MoveFileEx(selfPath, null, MoveFileDelayUntilReboot);
                }
            }
            catch { }
        }

        private static void Report(Action<int, string> reportProgress, int percent, string status)
        {
            if (reportProgress != null)
            {
                reportProgress(percent, status);
            }
        }

        private static void StopRunningGtmm(string expectedExePath)
        {
            string normalizedExpected = Path.GetFullPath(expectedExePath);
            Process[] processes = Process.GetProcessesByName("gtmm");
            foreach (Process proc in processes)
            {
                try
                {
                    string procPath = null;
                    try
                    {
                        procPath = proc.MainModule != null ? proc.MainModule.FileName : null;
                    }
                    catch { }

                    if (string.IsNullOrEmpty(procPath) ||
                        !string.Equals(Path.GetFullPath(procPath), normalizedExpected, StringComparison.OrdinalIgnoreCase))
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
                        try
                        {
                            proc.Kill();
                            proc.WaitForExit(3000);
                        }
                        catch { }
                    }
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }

        private static List<string> ReadManifestShortcuts(string manifestPath)
        {
            List<string> results = new List<string>();
            if (!File.Exists(manifestPath))
            {
                return results;
            }

            try
            {
                string[] lines = File.ReadAllLines(manifestPath);
                foreach (string rawLine in lines)
                {
                    string line = rawLine.Trim();
                    if (line.Length > 0)
                    {
                        results.Add(line);
                    }
                }
            }
            catch { }

            return results;
        }

        private static bool TryDeleteFileWithRetry(string path)
        {
            for (int i = 0; i < 20; i++)
            {
                if (!File.Exists(path))
                {
                    return true;
                }

                try
                {
                    File.Delete(path);
                    return true;
                }
                catch
                {
                    Thread.Sleep(200);
                }
            }

            return !File.Exists(path);
        }

        private static void TryDeleteDirectoryIfEmpty(string dir)
        {
            string root = Path.GetPathRoot(dir);
            if (!string.IsNullOrEmpty(root) &&
                string.Equals(dir, root, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            for (int i = 0; i < 10; i++)
            {
                if (!Directory.Exists(dir))
                {
                    return;
                }

                try
                {
                    if (Directory.GetFileSystemEntries(dir).Length == 0)
                    {
                        Directory.Delete(dir, false);
                    }
                    return;
                }
                catch
                {
                    Thread.Sleep(200);
                }
            }
        }
    }

    internal sealed class UninstallProgressForm : Form
    {
        private readonly string _installDir;
        private readonly int _parentPid;
        private readonly bool _skipRegistry;
        private readonly Font _bodyFont;
        private readonly Font _titleFont;
        private readonly Label _titleLabel;
        private readonly Label _statusLabel;
        private readonly ProgressBar _progressBar;
        private readonly Button _closeButton;
        private bool _finished;
        private int _exitCode;

        public int ExitCode
        {
            get { return _exitCode; }
        }

        public UninstallProgressForm(string installDir, int parentPid, bool skipRegistry)
        {
            _installDir = installDir;
            _parentPid = parentPid;
            _skipRegistry = skipRegistry;

            _bodyFont = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            _titleFont = new Font("Segoe UI", 12f, FontStyle.Bold);

            Text = "Uninstall GTMM";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(400, 168);
            BackColor = Color.FromArgb(247, 242, 250);
            Font = _bodyFont;

            _titleLabel = new Label();
            _titleLabel.Text = "Uninstalling GTMM...";
            _titleLabel.Font = _titleFont;
            _titleLabel.ForeColor = Color.FromArgb(29, 27, 32);
            _titleLabel.Location = new Point(20, 16);
            _titleLabel.Size = new Size(360, 26);
            Controls.Add(_titleLabel);

            _statusLabel = new Label();
            _statusLabel.Text = "Preparing to uninstall GTMM...";
            _statusLabel.ForeColor = Color.FromArgb(73, 69, 79);
            _statusLabel.Location = new Point(20, 44);
            _statusLabel.Size = new Size(360, 38);
            Controls.Add(_statusLabel);

            _progressBar = new ProgressBar();
            _progressBar.Minimum = 0;
            _progressBar.Maximum = 100;
            _progressBar.Value = 5;
            _progressBar.Location = new Point(20, 90);
            _progressBar.Size = new Size(360, 18);
            Controls.Add(_progressBar);

            _closeButton = new Button();
            _closeButton.Text = "Close";
            _closeButton.Enabled = false;
            _closeButton.Location = new Point(292, 122);
            _closeButton.Size = new Size(88, 30);
            _closeButton.FlatStyle = FlatStyle.Flat;
            _closeButton.FlatAppearance.BorderSize = 0;
            _closeButton.BackColor = Color.FromArgb(103, 80, 164);
            _closeButton.ForeColor = Color.White;
            _closeButton.Click += delegate { Close(); };
            Controls.Add(_closeButton);
            AcceptButton = _closeButton;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_titleFont != null) _titleFont.Dispose();
                if (_bodyFont != null) _bodyFont.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Thread worker = new Thread(RunUninstallWorker);
            worker.IsBackground = true;
            worker.Start();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_finished)
            {
                e.Cancel = true;
                return;
            }
            base.OnFormClosing(e);
        }

        private void RunUninstallWorker()
        {
            int code = 1;
            string errorMessage = null;
            try
            {
                code = Program.ExecuteUninstall(_installDir, _parentPid, _skipRegistry, UpdateProgress, out errorMessage);
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                code = 1;
            }

            SafeInvoke(delegate
            {
                _exitCode = code;
                _finished = true;
                if (code == 0)
                {
                    _titleLabel.Text = "GTMM has been uninstalled.";
                    _statusLabel.Text = "All GTMM files and shortcuts have been removed.";
                    _progressBar.Value = 100;
                }
                else
                {
                    _titleLabel.Text = "Uninstall failed";
                    _statusLabel.Text = string.IsNullOrEmpty(errorMessage)
                        ? "Could not remove GTMM."
                        : errorMessage;
                }
                _closeButton.Enabled = true;
                _closeButton.Focus();
            });
        }

        private void UpdateProgress(int percent, string status)
        {
            SafeInvoke(delegate
            {
                if (_finished)
                {
                    return;
                }
                int clamped = Math.Max(0, Math.Min(100, percent));
                _progressBar.Value = clamped;
                _statusLabel.Text = status;
            });
        }

        private void SafeInvoke(MethodInvoker action)
        {
            try
            {
                if (IsDisposed || !IsHandleCreated)
                {
                    return;
                }
                if (InvokeRequired)
                {
                    BeginInvoke(action);
                }
                else
                {
                    action();
                }
            }
            catch { }
        }
    }
}
