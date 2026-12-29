using System.IO;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Stavefall.App.Controls;
using Stavefall.App.Diagnostics;
using Stavefall.App.Localization;
using Stavefall.App.Platform;
using Stavefall.App.ViewModels;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace Stavefall.App.Views;

/// <summary>Settings workspace covering MIDI devices, latency, grading windows, theme/text scaling, hand colors, and diagnostics.</summary>
public sealed partial class SettingsView : UserControl
{
    private const double CompactCardBreakpointPx = 680.0;
    private WinUiInputPaneController? _inputPaneController;
    private bool _noticesLoaded, _languageSubscribed;
    private bool? _isCompactCards;

    /// <summary>Initializes a new instance of <see cref="SettingsView"/>.</summary>
    public SettingsView()
    {
        InitializeComponent();
        Version? v = Assembly.GetExecutingAssembly().GetName().Version;
        AppVersionText.Text = $"{(v is not null ? $"Stavefall v{v.Major}.{v.Minor}.{v.Build}" : "Stavefall")} · MIDI Backend: {MidiBackendInfo.BackendName}";
        Loaded += OnViewLoaded;
        SizeChanged += OnViewSizeChanged;
        Unloaded += OnViewUnloaded;
    }

    private SettingsViewModel? ViewModel => DataContext as SettingsViewModel;

    /// <summary>Shows or hides the Windows contrast theme informational banner.</summary>
    public void ApplyContrastNotice(bool isHighContrast)
    {
        SettingsContrastThemeNotice.Visibility = isHighContrast ? Visibility.Visible : Visibility.Collapsed;
        SettingsContrastThemeNotice.IsOpen = isHighContrast;
    }

    private void OnViewLoaded(object sender, RoutedEventArgs e)
    {
        if (!_languageSubscribed)
        {
            _languageSubscribed = true;
            LocalizationService.Instance.LanguageChanged += OnLocalizationLanguageChanged;
        }
        if (_inputPaneController is null && ((App)Application.Current).MainWindow is { } window)
        {
            _inputPaneController = WinUiInputPaneController.TryAttach(WindowNative.GetWindowHandle(window), SettingsScrollViewer);
        }
    }

    private void OnViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (_languageSubscribed)
        {
            _languageSubscribed = false;
            LocalizationService.Instance.LanguageChanged -= OnLocalizationLanguageChanged;
        }
        _inputPaneController?.Dispose();
        _inputPaneController = null;
    }

    private void OnLocalizationLanguageChanged()
    {
        RefreshComboBoxItemTemplate(SettingsOutputModeComboBox);
        RefreshComboBoxItemTemplate(PlayModeStartReadinessComboBox);
        RefreshComboBoxItemTemplate(SettingsThemeComboBox);
    }

    private static void RefreshComboBoxItemTemplate(ComboBox combo) => ViewLayoutHelpers.RefreshComboBoxItemTemplate(combo);

    private void OnActionInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args) => SettingsActionInfoBar.Visibility = Visibility.Collapsed;

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 1.0)
        {
            return;
        }
        bool compact = e.NewSize.Width < CompactCardBreakpointPx;
        if (compact == _isCompactCards)
        {
            return;
        }
        _isCompactCards = compact;
        UpdateAutoFingeringComboBoxSizing(compact);
        foreach (UIElement child in SettingsCardsPanel.Children)
        {
            if (child is SettingsCard card)
            {
                card.SetCompact(compact);
            }
        }
        ApplyResponsiveCard(PlayModeReadinessCtrlCol, PlayModeReadinessActionsPanel, compact);
    }

    private void UpdateAutoFingeringComboBoxSizing(bool compact)
    {
        double minWidth = compact ? 0.0 : 200.0;
        double maxWidth = compact ? double.PositiveInfinity : 260.0;
        SettingsDefaultHandSizeComboBox.MinWidth = minWidth;
        SettingsDefaultHandSizeComboBox.MaxWidth = maxWidth;
        SettingsDefaultFingeringDepthComboBox.MinWidth = minWidth;
        SettingsDefaultFingeringDepthComboBox.MaxWidth = maxWidth;
        SettingsDefaultHandScopeComboBox.MinWidth = minWidth;
        SettingsDefaultHandScopeComboBox.MaxWidth = maxWidth;
    }

    private static void ApplyResponsiveCard(ColumnDefinition ctrlCol, FrameworkElement control, bool compact) =>
        ViewLayoutHelpers.ApplyResponsiveCard(ctrlCol, control, compact);

    private void OnRightHandPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string hex } && ViewModel is { } vm)
        {
            vm.SelectRightHandPresetCommand.Execute(hex);
        }
    }
    private void OnLeftHandPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string hex } && ViewModel is { } vm)
        {
            vm.SelectLeftHandPresetCommand.Execute(hex);
        }
    }

    private async void OnBackupDataClick(object sender, RoutedEventArgs e)
    {
        if (((App)Application.Current).MainWindow is not { } window)
        {
            return;
        }
        try
        {
            StorageFile? file = await ViewLayoutHelpers.CreateSavePicker(window, $"stavefall-backup-{DateTime.Now:yyyyMMdd}", "ZIP archive", ".zip").PickSaveFileAsync();
            if (file is null)
            {
                return;
            }
            int count = await Task.Run(() => { using FileStream fs = File.Create(file.Path); return window.ViewModel.WriteDataBackup(fs); });
            ViewLayoutHelpers.ShowInfoBar(SettingsActionInfoBar, InfoBarSeverity.Success, $"Saved backup ({count} file(s)) to {file.Name}.");
        }
        catch (Exception ex) { ViewLayoutHelpers.ShowInfoBar(SettingsActionInfoBar, InfoBarSeverity.Error, $"Could not export backup archive: {ex.Message}"); }
    }

    private async void OnRestoreBackupClick(object sender, RoutedEventArgs e)
    {
        if (((App)Application.Current).MainWindow is not { } window)
        {
            return;
        }
        try
        {
            var confirm = new ContentDialog
            {
                Title = LocalizationService.GetString("Settings_RestoreConfirmTitle"),
                Content = LocalizationService.GetString("Settings_RestoreConfirmBody"),
                PrimaryButtonText = LocalizationService.GetString("Settings_RestoreConfirmPrimary"),
                CloseButtonText = LocalizationService.GetString("Settings_RestoreConfirmCancel"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await UiDialogGate.Shared.ShowAsync(confirm, this, RestoreBackupButton) != ContentDialogResult.Primary)
            {
                return;
            }
            StorageFile? file = await ViewLayoutHelpers.CreateOpenPicker(window, PickerLocationId.DocumentsLibrary, null, ".zip").PickSingleFileAsync();
            if (file is null)
            {
                return;
            }
            RestoreBackupButton.IsEnabled = BackupDataButton.IsEnabled = false;
            try
            {
                RestoreResult result = await Task.Run(() => window.ViewModel.RestoreDataBackupFromZip(file.Path));
                await window.ViewModel.ReloadFromRestoredStorageAsync();
                string suffix = result.SettingsRestored ? LocalizationService.GetString("Settings_RestoreSuccessWithSettings") : string.Empty;
                string summary = LocalizationService.Format("Settings_RestoreSuccessFormat", result.SongsRestored, result.RunsRestored, suffix);
                ViewLayoutHelpers.ShowInfoBar(SettingsActionInfoBar, string.IsNullOrWhiteSpace(result.Warning) ? InfoBarSeverity.Success : InfoBarSeverity.Warning, string.IsNullOrWhiteSpace(result.Warning) ? summary : $"{summary} {result.Warning}");
            }
            finally { RestoreBackupButton.IsEnabled = BackupDataButton.IsEnabled = true; }
        }
        catch (Exception ex) { ViewLayoutHelpers.ShowInfoBar(SettingsActionInfoBar, InfoBarSeverity.Error, $"Could not restore backup archive: {ex.Message}"); }
    }

    private async void OnOpenLogFolderClick(object sender, RoutedEventArgs e)
    {
        string? logDir = PackagedStoragePaths.ResolveOpenLogFolderPath(AppDiagnostics.Sink?.LogDirectory);
        if (string.IsNullOrWhiteSpace(logDir) || !Directory.Exists(logDir))
        {
            ViewLayoutHelpers.ShowInfoBar(SettingsActionInfoBar, InfoBarSeverity.Informational, "Diagnostic log folder has not been created yet.");
            return;
        }
        try
        {
            await Launcher.LaunchFolderPathAsync(logDir);
        }
        catch (Exception ex) { ViewLayoutHelpers.ShowInfoBar(SettingsActionInfoBar, InfoBarSeverity.Error, $"Could not open log folder: {ex.Message}"); }
    }

    private async void OnPrivacyPolicyClick(object sender, RoutedEventArgs e) => await LaunchExternalUriAsync(AppLinks.PrivacyPolicy);
    private async void OnSupportLinkClick(object sender, RoutedEventArgs e) => await LaunchExternalUriAsync(AppLinks.Support);
    private async void OnRepositoryLinkClick(object sender, RoutedEventArgs e) => await LaunchExternalUriAsync(AppLinks.Repository);

    private async Task LaunchExternalUriAsync(Uri uri)
    {
        try
        {
            _ = await Launcher.LaunchUriAsync(uri);
        }
        catch (Exception ex) { ViewLayoutHelpers.ShowInfoBar(SettingsActionInfoBar, InfoBarSeverity.Error, $"Could not open link: {ex.Message}"); }
    }

    private void OnNoticesExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        if (_noticesLoaded)
        {
            return;
        }
        _noticesLoaded = true;
        using Stream? embedded = Assembly.GetExecutingAssembly().GetManifestResourceStream(AppLinks.ThirdPartyNoticesResource);
        if (embedded is not null)
        {
            using var reader = new StreamReader(embedded);
            ThirdPartyNoticesText.Text = reader.ReadToEnd();
            return;
        }
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "THIRD_PARTY_NOTICES.md");
            if (File.Exists(candidate))
            {
                ThirdPartyNoticesText.Text = File.ReadAllText(candidate);
                return;
            }
        }
        ThirdPartyNoticesText.Text = AppLinks.ReadThirdPartyNotices();
    }
}
