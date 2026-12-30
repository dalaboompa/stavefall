using System.IO;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Stavefall.App.Controls;
using Stavefall.App.Diagnostics;
using Stavefall.App.Localization;
using Stavefall.App.Platform;
using Stavefall.App.ViewModels;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Windows.System;
using WinRT.Interop;

namespace Stavefall.App.Views;

/// <summary>Settings workspace covering MIDI devices, latency, grading windows, theme/text scaling, hand colors, and diagnostics.</summary>
public sealed partial class SettingsView : UserControl
{
    private const double CompactCardBreakpointPx = 680.0;
    private const double ReadinessCompactBreakpointPx = 900.0;
    private const double BackupCardCompactBreakpointPx = 1040.0;
    private WinUiInputPaneController? _inputPaneController;
    private bool _noticesLoaded, _languageSubscribed, _isBackupOrRestoreRunning;
    private bool? _isCompactCards;
    private bool? _isReadinessCompact;
    private bool? _isBackupCompact;

    /// <summary>Initializes a new instance of <see cref="SettingsView"/>.</summary>
    public SettingsView()
    {
        InitializeComponent();
        UpdateVersionCaption();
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

    private void UpdateVersionCaption()
    {
        Version? v = Assembly.GetExecutingAssembly().GetName().Version;
        string versionText = v is not null ? $"Stavefall v{v.Major}.{v.Minor}.{v.Build}" : "Stavefall";
        AppVersionText.Text = LocalizationService.Format("Midi_BackendCaptionFormat", versionText, MidiBackendInfo.BackendName);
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
        UpdateVersionCaption();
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
        bool readinessCompact = e.NewSize.Width < ReadinessCompactBreakpointPx;
        bool backupCompact = e.NewSize.Width < BackupCardCompactBreakpointPx;

        if (compact != _isCompactCards)
        {
            _isCompactCards = compact;
            foreach (UIElement child in SettingsCardsPanel.Children)
            {
                if (child is SettingsCard card && !ReferenceEquals(card, LibraryBackupCard))
                {
                    card.SetCompact(compact);
                }
            }
            ApplyResponsiveCard(RightHandHexCtrlCol, RightHandHexTextBox, compact);
            ApplyResponsiveCard(LeftHandHexCtrlCol, LeftHandHexTextBox, compact);
            UpdateTimingWindowsLayout(compact);
            RightHandPresetList.Padding = LeftHandPresetList.Padding = compact ? new Thickness(0) : new Thickness(44, 0, 0, 0);
        }

        if (readinessCompact != _isReadinessCompact)
        {
            _isReadinessCompact = readinessCompact;
            ApplyResponsiveCard(PlayModeReadinessCtrlCol, PlayModeReadinessActionsPanel, readinessCompact);
        }

        if (backupCompact != _isBackupCompact)
        {
            _isBackupCompact = backupCompact;
            LibraryBackupCard.SetCompact(backupCompact);
        }
    }

    private void UpdateTimingWindowsLayout(bool compact)
    {
        TimingWindowsGrid.Padding = compact ? new Thickness(0) : new Thickness(36, 0, 0, 0);
        TimingWindowsGrid.ColumnSpacing = compact ? 0.0 : 12.0;
        TimingGoodCol.Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        TimingOkCol.Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetRow(TimingGoodPanel, compact ? 1 : 0);
        Grid.SetColumn(TimingGoodPanel, compact ? 0 : 1);
        Grid.SetRow(TimingOkPanel, compact ? 2 : 0);
        Grid.SetColumn(TimingOkPanel, compact ? 0 : 2);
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
        if (_isBackupOrRestoreRunning || ((App)Application.Current).MainWindow is not { } window)
        {
            return;
        }
        _isBackupOrRestoreRunning = true;
        SetDataActionButtonsEnabled(false);
        try
        {
            PickFileResult? file = await ViewLayoutHelpers
                .CreateSavePicker(
                    window,
                    $"stavefall-backup-{DateTime.Now:yyyyMMdd}",
                    LocalizationService.GetString("Settings_BackupZipFileType"),
                    ".zip")
                .PickSaveFileAsync();
            if (file is null || string.IsNullOrWhiteSpace(file.Path))
            {
                return;
            }
            string destinationPath = file.Path;
            int count = await Task.Run(() => ViewLayoutHelpers.WriteFileAtomically(destinationPath, tempPath =>
            {
                using FileStream fs = File.Create(tempPath);
                int written = window.ViewModel.WriteDataBackup(fs);
                fs.Flush(flushToDisk: true);
                return written;
            }));
            if (IsLoaded)
            {
                ViewLayoutHelpers.ShowInfoBar(
                    SettingsActionInfoBar,
                    InfoBarSeverity.Success,
                    LocalizationService.Format("Settings_BackupSuccessFormat", count, Path.GetFileName(destinationPath)));
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                ViewLayoutHelpers.ShowInfoBar(
                    SettingsActionInfoBar,
                    InfoBarSeverity.Error,
                    LocalizationService.Format("Settings_BackupErrorFormat", ex.Message));
            }
        }
        finally
        {
            _isBackupOrRestoreRunning = false;
            if (IsLoaded)
            {
                SetDataActionButtonsEnabled(true);
            }
        }
    }

    private async void OnRestoreBackupClick(object sender, RoutedEventArgs e)
    {
        if (_isBackupOrRestoreRunning || ((App)Application.Current).MainWindow is not { } window)
        {
            return;
        }
        _isBackupOrRestoreRunning = true;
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
            AutomationProperties.SetAutomationId(confirm, "RestoreBackupConfirmDialog");
            if (await UiDialogGate.Shared.ShowAsync(confirm, this, RestoreBackupButton) != ContentDialogResult.Primary)
            {
                return;
            }
            PickFileResult? file = await ViewLayoutHelpers
                .CreateOpenPicker(window, PickerLocationId.DocumentsLibrary, null, ".zip")
                .PickSingleFileAsync();
            if (file is null || string.IsNullOrWhiteSpace(file.Path))
            {
                return;
            }
            SetDataActionButtonsEnabled(false);
            try
            {
                string backupPath = file.Path;
                RestoreResult result = await Task.Run(() => window.ViewModel.RestoreDataBackupFromZip(backupPath));
                await window.ViewModel.ReloadFromRestoredStorageAsync();
                if (IsLoaded)
                {
                    string suffix = result.SettingsRestored ? LocalizationService.GetString("Settings_RestoreSuccessWithSettings") : string.Empty;
                    string summary = LocalizationService.Format("Settings_RestoreSuccessFormat", result.SongsRestored, result.RunsRestored, suffix);
                    ViewLayoutHelpers.ShowInfoBar(
                        SettingsActionInfoBar,
                        string.IsNullOrWhiteSpace(result.Warning) ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                        string.IsNullOrWhiteSpace(result.Warning) ? summary : $"{summary} {result.Warning}");
                }
            }
            finally
            {
                if (IsLoaded)
                {
                    SetDataActionButtonsEnabled(true);
                }
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                ViewLayoutHelpers.ShowInfoBar(
                    SettingsActionInfoBar,
                    InfoBarSeverity.Error,
                    LocalizationService.Format("Settings_RestoreErrorFormat", ex.Message));
            }
        }
        finally
        {
            _isBackupOrRestoreRunning = false;
        }
    }

    private async void OnResetDefaultsClick(object sender, RoutedEventArgs e)
    {
        if (_isBackupOrRestoreRunning || ViewModel is not { } vm)
        {
            return;
        }
        var confirm = new ContentDialog
        {
            Title = LocalizationService.GetString("Dialog_ResetDefaults_Title"),
            Content = LocalizationService.GetString("Dialog_ResetDefaults_Body"),
            PrimaryButtonText = LocalizationService.GetString("Dialog_ResetDefaults_Primary"),
            CloseButtonText = LocalizationService.GetString("Dialog_ResetDefaults_Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        AutomationProperties.SetAutomationId(confirm, "ResetDefaultsConfirmDialog");
        if (await UiDialogGate.Shared.ShowAsync(confirm, this, ResetDefaultsButton) == ContentDialogResult.Primary
            && IsLoaded
            && ReferenceEquals(ViewModel, vm)
            && vm.ResetToDefaultsCommand.CanExecute(null))
        {
            vm.ResetToDefaultsCommand.Execute(null);
        }
    }

    private void SetDataActionButtonsEnabled(bool enabled) =>
        RestoreBackupButton.IsEnabled = BackupDataButton.IsEnabled = ResetDefaultsButton.IsEnabled = enabled;

    private async void OnOpenLogFolderClick(object sender, RoutedEventArgs e)
    {
        AppDiagnostics.Flush();
        string? logDir = PackagedStoragePaths.ResolveOpenLogFolderPath(AppDiagnostics.Sink?.LogDirectory);
        if (string.IsNullOrWhiteSpace(logDir) || !Directory.Exists(logDir))
        {
            ViewLayoutHelpers.ShowInfoBar(
                SettingsActionInfoBar,
                InfoBarSeverity.Informational,
                LocalizationService.GetString("Settings_LogsNotCreated"));
            return;
        }
        try
        {
            _ = await Launcher.LaunchFolderPathAsync(logDir);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                ViewLayoutHelpers.ShowInfoBar(
                    SettingsActionInfoBar,
                    InfoBarSeverity.Error,
                    LocalizationService.Format("Settings_LogsOpenErrorFormat", ex.Message));
            }
        }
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
#if DEBUG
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
#endif
        ThirdPartyNoticesText.Text = AppLinks.ReadThirdPartyNotices();
    }
}
