using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Stavefall.App.Diagnostics;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Diagnostics;

namespace Stavefall.App.Views;

/// <summary>Settings workspace view for configuring MIDI devices, latency, grading, colors, and defaults.</summary>
public partial class SettingsView : UserControl
{
    private enum DensityTier
    {
        Compact, Medium, Wide
    }

    private readonly InputPaneOcclusionController _occlusion;
    private bool _handlersAttached, _isStackedCards, _isStackedTiming, _layoutInitialized;
    private DensityTier _densityTier;

    static SettingsView() => UiaAccessibilityHelper.EnsureInitialized();

    /// <summary>Initializes a new instance of <see cref="SettingsView"/>.</summary>
    public SettingsView()
    {
        InitializeComponent();
        AboutVersionTextBlock.Text = $"Stavefall {AppVersionInfo.InformationalVersion}";
        _occlusion = new InputPaneOcclusionController(this, SettingsScrollViewer, default, useParentBounds: false);
        AttachHandlers();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachHandlers();
        if (Bounds.Width > 0)
        {
            UpdateResponsiveLayout(Bounds.Width);
        }
        _occlusion.Attach();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachHandlers();
        _occlusion.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private void AttachHandlers()
    {
        if (_handlersAttached)
        {
            return;
        }
        _handlersAttached = true;
        SizeChanged += OnSettingsSizeChanged;
        SettingsDevicesGrid.PointerReleased += OnDevicesGridPointerReleased;
        SettingsScrollViewer.GotFocus += OnScrollViewerGotFocus;
    }

    private void DetachHandlers()
    {
        if (!_handlersAttached)
        {
            return;
        }
        _handlersAttached = false;
        SizeChanged -= OnSettingsSizeChanged;
        SettingsDevicesGrid.PointerReleased -= OnDevicesGridPointerReleased;
        SettingsScrollViewer.GotFocus -= OnScrollViewerGotFocus;
    }

    private void OnSettingsSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveLayout(e.NewSize.Width);
        _occlusion.UpdateOcclusion();
    }
    private void OnScrollViewerGotFocus(object? sender, GotFocusEventArgs e) => _occlusion.OnGotFocus(e.Source as Control);

    private void OnDevicesGridPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch || SettingsOutputDeviceComboBox.IsEnabled)
        {
            return;
        }
        Point pos = e.GetPosition(SettingsDevicesGrid);
        if (SettingsOutputDeviceComboBox.Bounds.Contains(pos) || SettingsOutputDeviceLabel.Bounds.Contains(pos) || ReferenceEquals(e.Source, SettingsOutputDeviceLabel))
        {
            FlyoutBase.ShowAttachedFlyout(SettingsOutputDeviceComboBox);
            e.Handled = true;
        }
    }

    private void UpdateResponsiveLayout(double width)
    {
        if (!double.IsFinite(width) || width <= 0)
        {
            return;
        }
        bool isStackedCards = width < 580.0;
        bool isStackedTiming = width < 836.0;
        DensityTier tier = width < 700.0 ? DensityTier.Compact : width < 960.0 ? DensityTier.Medium : DensityTier.Wide;
        if (_layoutInitialized && isStackedCards == _isStackedCards && isStackedTiming == _isStackedTiming && tier == _densityTier)
        {
            return;
        }
        _layoutInitialized = true;
        _isStackedCards = isStackedCards;
        _isStackedTiming = isStackedTiming;
        _densityTier = tier;

        SettingsCardsGrid.ColumnDefinitions = new ColumnDefinitions(isStackedCards ? "*" : "*,*");
        SettingsCardsGrid.RowDefinitions = new RowDefinitions(isStackedCards ? "Auto,Auto" : "Auto");
        SettingsCardsGrid.ColumnSpacing = isStackedCards ? 0 : (tier == DensityTier.Compact ? 6 : tier == DensityTier.Medium ? 8 : 12);
        SettingsCardsGrid.RowSpacing = isStackedCards ? 8 : 0;
        Grid.SetRow(SettingsLeftColumn, 0);
        Grid.SetColumn(SettingsLeftColumn, 0);
        Grid.SetRow(SettingsRightColumn, isStackedCards ? 1 : 0);
        Grid.SetColumn(SettingsRightColumn, isStackedCards ? 0 : 1);

        SettingsTimingWindowsGrid.ColumnDefinitions = new ColumnDefinitions(isStackedTiming ? "*,*" : "*,*,*");
        SettingsTimingWindowsGrid.RowDefinitions = new RowDefinitions(isStackedTiming ? "Auto,Auto" : "Auto");
        Grid.SetRow(SettingsPerfectStack, 0);
        Grid.SetColumn(SettingsPerfectStack, 0);
        Grid.SetRow(SettingsGoodStack, 0);
        Grid.SetColumn(SettingsGoodStack, 1);
        Grid.SetRow(SettingsOkStack, isStackedTiming ? 1 : 0);
        Grid.SetColumn(SettingsOkStack, isStackedTiming ? 0 : 2);

        SettingsRootStack.Margin = tier == DensityTier.Compact ? new Thickness(10, 6) : tier == DensityTier.Medium ? new Thickness(12, 10) : new Thickness(16, 12);
        SettingsRootStack.Spacing = tier == DensityTier.Compact ? 8 : tier == DensityTier.Medium ? 10 : 12;
        Thickness cardPad = tier == DensityTier.Compact ? new Thickness(10, 6) : tier == DensityTier.Medium ? new Thickness(10, 8) : new Thickness(12, 8);
        foreach (Border card in new[] { SettingsDevicesCard, SettingsLatencyCard, SettingsAppearanceCard, SettingsColorsCard })
        {
            card.Padding = cardPad;
        }

        bool compactCols = tier == DensityTier.Compact;
        double spacing = compactCols ? 6 : 8;
        SettingsDevicesGrid.ColumnDefinitions = new ColumnDefinitions(compactCols ? "84,*" : "116,*");
        SettingsAppearanceGrid.ColumnDefinitions = new ColumnDefinitions(compactCols ? "82,*" : "116,*");
        string handSpec = compactCols ? "70,22,92,*" : "84,24,116,*";
        SettingsRightHandGrid.ColumnDefinitions = new ColumnDefinitions(handSpec);
        SettingsLeftHandGrid.ColumnDefinitions = new ColumnDefinitions(handSpec);
        foreach (Grid g in new[] { SettingsDevicesGrid, SettingsAppearanceGrid, SettingsRightHandGrid, SettingsLeftHandGrid })
        {
            g.ColumnSpacing = spacing;
        }
    }

    private void OnPrivacyPolicyClick(object? sender, RoutedEventArgs e) => LaunchUri(AppLinks.PrivacyPolicy);
    private void OnSupportClick(object? sender, RoutedEventArgs e) => LaunchUri(AppLinks.Support);

    private void OnNoticesExpanding(object? sender, CancelRoutedEventArgs e)
    {
        // Loaded on first expand: the notices are ~15 KB of text that most users never open.
        if (string.IsNullOrEmpty(AboutNoticesTextBlock.Text))
        {
            AboutNoticesTextBlock.Text = AppLinks.ReadThirdPartyNotices();
        }
    }

    private async void OnBackupClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { StorageProvider: { } provider } topLevel || topLevel.DataContext is not MainViewModel vm)
        {
            return;
        }
        try
        {
            IStorageFile? file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Back up Stavefall data",
                SuggestedFileName = $"Stavefall backup {DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.zip",
                DefaultExtension = "zip",
                FileTypeChoices = [new FilePickerFileType("Zip archive") { Patterns = ["*.zip"] }],
                ShowOverwritePrompt = true,
            });
            if (file is null)
            {
                return;
            }
            int count;
            await using (Stream stream = await file.OpenWriteAsync())
            {
                if (stream.CanSeek)
                {
                    stream.SetLength(0);
                }
                count = vm.WriteDataBackup(stream);
            }

            ShowBackupStatus($"Saved a backup of {count.ToString(CultureInfo.CurrentCulture)} files to {file.Name}. To restore it, see README.txt inside.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AppLog.Warn("Settings", "Backup failed.", ex);
            ShowBackupStatus("Could not save the backup. Choose another folder and try again.");
        }
    }

    private void ShowBackupStatus(string text)
    {
        AboutBackupStatusTextBlock.Text = text;
        AboutBackupStatusTextBlock.IsVisible = true;
    }

    private void OnOpenLogFolderClick(object? sender, RoutedEventArgs e)
    {
        string? directory = AppDiagnostics.Sink?.LogDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(directory);
            _ = TopLevel.GetTopLevel(this)?.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(directory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("Settings", $"Could not open log folder '{directory}'.", ex);
        }
    }

    private void LaunchUri(Uri uri)
    {
        if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
        {
            _ = launcher.LaunchUriAsync(uri);
        }
    }
}
