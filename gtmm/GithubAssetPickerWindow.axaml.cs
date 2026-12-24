using System.Collections.Generic;
using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using gtmm.Services;

namespace gtmm;

public partial class GithubAssetPickerWindow : Window
{
    private GithubReleaseAsset? _pendingSelection;

    public GithubReleaseAsset? SelectedAsset { get; private set; }

    public GithubAssetPickerWindow() : this(Array.Empty<GithubReleaseAsset>())
    {
    }

    public GithubAssetPickerWindow(IReadOnlyList<GithubReleaseAsset> assets)
    {
        InitializeComponent();
        if (assets.Count > 0)
        {
            _pendingSelection = assets[0];
        }
        UpdateSelectedAssetText();
        AssetItemsControl.ItemsSource = assets;
        AssetPopup.PlacementTarget = AssetSelectorButton;
    }

    private void OnTrackClick(object? sender, RoutedEventArgs e)
    {
        if (_pendingSelection != null)
        {
            SelectedAsset = _pendingSelection;
            Close();
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        SelectedAsset = null;
        Close();
    }

    private void OnAssetSelectorClick(object? sender, RoutedEventArgs e)
    {
        AssetPopup.IsOpen = !AssetPopup.IsOpen;
    }

    private void OnAssetOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: GithubReleaseAsset asset })
        {
            _pendingSelection = asset;
            UpdateSelectedAssetText();
            AssetPopup.IsOpen = false;
        }
    }

    private void UpdateSelectedAssetText()
    {
        SelectedAssetNameText.Text = _pendingSelection?.Name ?? "";
    }
}
