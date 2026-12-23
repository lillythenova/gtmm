using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using gtmm.Installer.Services;

namespace gtmm.Installer;

public partial class MainWindow : Window
{
    private const double ProgressTrackWidth = 560.0;

    private readonly InstallEngine _installEngine = new();

    private int _pageIndex;
    private bool _createStartMenuShortcut = true;
    private bool _createDesktopShortcut = true;
    private bool _launchAfterInstall = true;
    private bool _isInstalling;
    private bool _installSucceeded;
    private bool _installFailed;
    private string? _installedExePath;

    public MainWindow()
    {
        InitializeComponent();
        InstallPathBox.Text = InstallEngine.GetDefaultInstallDirectory();
        UpdatePageUi();
    }

    private void OnDragSurfacePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.Source is Visual visual && IsInteractiveVisual(visual))
        {
            return;
        }

        BeginMoveDrag(e);
    }

    private static bool IsInteractiveVisual(Visual visual)
    {
        for (Visual? current = visual; current != null; current = current.GetVisualParent())
        {
            if (current is Button or TextBox)
            {
                return true;
            }
            if (current is Border border && border.Cursor is not null)
            {
                return true;
            }
        }

        return false;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_isInstalling)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        if (!_isInstalling)
        {
            Close();
        }
    }

    private async void OnBrowseFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose GTMM Installation Folder",
                AllowMultiple = false
            });

            if (folders.Count > 0)
            {
                string? picked = folders[0].TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    InstallPathBox.Text = InstallEngine.ResolvePickedFolderPath(picked);
                }
            }
        }
        catch { }
    }

    private void OnStartMenuRowPressed(object? sender, PointerPressedEventArgs e)
    {
        _createStartMenuShortcut = !_createStartMenuShortcut;
        StartMenuCheckBox.Classes.Set("checked", _createStartMenuShortcut);
        StartMenuCheckIcon.IsVisible = _createStartMenuShortcut;
        e.Handled = true;
    }

    private void OnDesktopRowPressed(object? sender, PointerPressedEventArgs e)
    {
        _createDesktopShortcut = !_createDesktopShortcut;
        DesktopCheckBox.Classes.Set("checked", _createDesktopShortcut);
        DesktopCheckIcon.IsVisible = _createDesktopShortcut;
        e.Handled = true;
    }

    private void OnLaunchAfterRowPressed(object? sender, PointerPressedEventArgs e)
    {
        _launchAfterInstall = !_launchAfterInstall;
        LaunchAfterCheckBox.Classes.Set("checked", _launchAfterInstall);
        LaunchAfterCheckIcon.IsVisible = _launchAfterInstall;
        e.Handled = true;
    }

    private void OnBackClick(object? sender, RoutedEventArgs e)
    {
        if (_isInstalling)
        {
            return;
        }

        if (_pageIndex == 3 && _installFailed)
        {
            _installFailed = false;
            _pageIndex = 1;
            UpdatePageUi();
            return;
        }

        if (_pageIndex > 0)
        {
            _pageIndex--;
            UpdatePageUi();
        }
    }

    private async void OnNextClick(object? sender, RoutedEventArgs e)
    {
        if (_isInstalling)
        {
            return;
        }

        if (_pageIndex == 0)
        {
            _pageIndex = 1;
            UpdatePageUi();
            return;
        }

        if (_pageIndex == 1)
        {
            if (string.IsNullOrWhiteSpace(InstallPathBox.Text))
            {
                InstallPathBox.Text = InstallEngine.GetDefaultInstallDirectory();
            }
            _pageIndex = 2;
            UpdatePageUi();
            return;
        }

        if (_pageIndex == 2)
        {
            _pageIndex = 3;
            await RunInstallAsync();
            return;
        }

        if (_pageIndex == 3)
        {
            if (_installFailed)
            {
                await RunInstallAsync();
                return;
            }

            if (_installSucceeded)
            {
                if (_launchAfterInstall && !string.IsNullOrWhiteSpace(_installedExePath) && File.Exists(_installedExePath))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = _installedExePath,
                            WorkingDirectory = Path.GetDirectoryName(_installedExePath) ?? "",
                            UseShellExecute = true
                        });
                    }
                    catch { }
                }
                Close();
            }
        }
    }

    private async Task RunInstallAsync()
    {
        _isInstalling = true;
        _installSucceeded = false;
        _installFailed = false;
        _installedExePath = null;

        InstallHeadlineText.Text = "installing GTMM...";
        InstallStatusText.Text = "Preparing installation...";
        ProgressFillBar.Width = 0;
        LaunchAfterPanel.IsVisible = false;
        UpdatePageUi();

        var options = new InstallOptions(
            InstallDirectory: (InstallPathBox.Text ?? "").Trim(),
            CreateStartMenuShortcut: _createStartMenuShortcut,
            CreateDesktopShortcut: _createDesktopShortcut);

        var progress = new Progress<InstallProgress>(report =>
        {
            if (!_isInstalling)
            {
                return;
            }
            double clamped = Math.Clamp(report.Percent, 0.0, 100.0);
            ProgressFillBar.Width = ProgressTrackWidth * (clamped / 100.0);
            InstallStatusText.Text = report.Status;
        });

        try
        {
            InstallResult result = await Task.Run(() => _installEngine.InstallAsync(options, progress));
            _installedExePath = result.InstalledExecutablePath;
            _installSucceeded = true;
            InstallHeadlineText.Text = "GTMM is installed!";
            InstallStatusText.Text = result.InstalledExecutablePath;
            ProgressFillBar.Width = ProgressTrackWidth;
            LaunchAfterPanel.IsVisible = true;
        }
        catch (Exception ex)
        {
            _installFailed = true;
            InstallHeadlineText.Text = "install failed";
            InstallStatusText.Text = ex.Message;
            LaunchAfterPanel.IsVisible = false;
        }
        finally
        {
            _isInstalling = false;
            UpdatePageUi();
        }
    }

    private void UpdatePageUi()
    {
        WelcomePage.IsVisible = _pageIndex == 0;
        LocationPage.IsVisible = _pageIndex == 1;
        ShortcutsPage.IsVisible = _pageIndex == 2;
        InstallPage.IsVisible = _pageIndex == 3;

        CloseButton.IsEnabled = !_isInstalling;

        if (_pageIndex == 0)
        {
            BackButton.IsVisible = true;
            BackButton.IsEnabled = false;
            NextButton.IsVisible = true;
            NextButton.IsEnabled = true;
            NextButton.Content = "Next";
        }
        else if (_pageIndex == 1)
        {
            BackButton.IsVisible = true;
            BackButton.IsEnabled = true;
            NextButton.IsVisible = true;
            NextButton.IsEnabled = true;
            NextButton.Content = "Next";
        }
        else if (_pageIndex == 2)
        {
            BackButton.IsVisible = true;
            BackButton.IsEnabled = true;
            NextButton.IsVisible = true;
            NextButton.IsEnabled = true;
            NextButton.Content = "start install";
        }
        else
        {
            if (_isInstalling)
            {
                BackButton.IsVisible = true;
                BackButton.IsEnabled = false;
                NextButton.IsVisible = true;
                NextButton.IsEnabled = false;
                NextButton.Content = "Installing...";
            }
            else if (_installSucceeded)
            {
                BackButton.IsVisible = false;
                NextButton.IsVisible = true;
                NextButton.IsEnabled = true;
                NextButton.Content = "Finish";
            }
            else
            {
                BackButton.IsVisible = true;
                BackButton.IsEnabled = true;
                NextButton.IsVisible = true;
                NextButton.IsEnabled = true;
                NextButton.Content = "Retry";
            }
        }
    }
}
