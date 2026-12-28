using System.IO;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
    private bool _noticesLoaded;
    private bool _isCompactCards;
    private bool _languageSubscribed;

    /// <summary>Initializes a new instance of <see cref="SettingsView"/>.</summary>
    public SettingsView()
    {
        InitializeComponent();
        Version? version = Assembly.GetExecutingAssembly().GetName().Version;
        string versionLabel = version is not null
            ? $"Stavefall v{version.Major}.{version.Minor}.{version.Build}"
            : "Stavefall";
        AppVersionText.Text = $"{versionLabel} · MIDI Backend: {MidiBackendInfo.BackendName}";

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

    private static void RefreshComboBoxItemTemplate(ComboBox combo)
    {
        DataTemplate? template = combo.ItemTemplate;
        if (template is not null)
        {
            combo.ItemTemplate = null;
            combo.ItemTemplate = template;
        }
    }

    private void OnActionInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
        => SettingsActionInfoBar.Visibility = Visibility.Collapsed;

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width > 1.0 && e.NewSize.Width < CompactCardBreakpointPx;
        if (compact == _isCompactCards)
        {
            return;
        }
        _isCompactCards = compact;

        ApplyResponsiveCard(MidiInputCtrlCol, SettingsInputDeviceComboBox, compact);
        ApplyResponsiveCard(OutputModeCtrlCol, SettingsOutputModeComboBox, compact);
        ApplyResponsiveCard(OutputPortCtrlCol, SettingsOutputDeviceComboBox, compact);
        ApplyResponsiveCard(DiscoveryCtrlCol, DiscoveryActionsPanel, compact);
        ApplyResponsiveCard(LatencyCtrlCol, LatencyActionsPanel, compact);
        ApplyResponsiveCard(PlayModeReadinessCtrlCol, PlayModeReadinessActionsPanel, compact);
        ApplyResponsiveCard(ThemeCtrlCol, SettingsThemeComboBox, compact);
        ApplyResponsiveCard(TextSizeCtrlCol, SettingsTextSizeComboBox, compact);
        ApplyResponsiveCard(LanguageCtrlCol, SettingsLanguageComboBox, compact);
        ApplyResponsiveCard(FallSpeedCtrlCol, FallSpeedControlPanel, compact);
        ApplyResponsiveCard(SplitPointCtrlCol, SplitPointControlPanel, compact);
        ApplyResponsiveCard(DefaultHandSizeCtrlCol, SettingsDefaultHandSizeComboBox, compact);
        ApplyResponsiveCard(DefaultFingeringDepthCtrlCol, SettingsDefaultFingeringDepthComboBox, compact);
        ApplyResponsiveCard(BackupCtrlCol, BackupActionsPanel, compact);
    }

    private static void ApplyResponsiveCard(ColumnDefinition ctrlCol, FrameworkElement control, bool compact)
    {
        if (compact)
        {
            ctrlCol.Width = new GridLength(0);
            Grid.SetRow(control, 1);
            Grid.SetColumn(control, 1);
            control.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            ctrlCol.Width = GridLength.Auto;
            Grid.SetRow(control, 0);
            Grid.SetColumn(control, 2);
            control.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }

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
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"stavefall-backup-{DateTime.Now:yyyyMMdd}"
            };
            picker.FileTypeChoices.Add("ZIP archive", [".zip"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));

            StorageFile? file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            int count = await Task.Run(() =>
            {
                using FileStream fs = File.Create(file.Path);
                return window.ViewModel.WriteDataBackup(fs);
            });

            SettingsActionInfoBar.Severity = InfoBarSeverity.Success;
            SettingsActionInfoBar.Message = $"Saved backup ({count} file(s)) to {file.Name}.";
            SettingsActionInfoBar.Visibility = Visibility.Visible;
            SettingsActionInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            SettingsActionInfoBar.Severity = InfoBarSeverity.Error;
            SettingsActionInfoBar.Message = $"Could not export backup archive: {ex.Message}";
            SettingsActionInfoBar.Visibility = Visibility.Visible;
            SettingsActionInfoBar.IsOpen = true;
        }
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
            ContentDialogResult? confirmResult = await UiDialogGate.Shared.ShowAsync(confirm, this);
            if (confirmResult != ContentDialogResult.Primary)
            {
                return;
            }

            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                ViewMode = PickerViewMode.List
            };
            picker.FileTypeFilter.Add(".zip");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));

            StorageFile? file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            RestoreBackupButton.IsEnabled = false;
            BackupDataButton.IsEnabled = false;
            try
            {
                RestoreResult result = await Task.Run(() => window.ViewModel.RestoreDataBackupFromZip(file.Path));
                await window.ViewModel.ReloadFromRestoredStorageAsync();

                string settingsSuffix = result.SettingsRestored
                    ? LocalizationService.GetString("Settings_RestoreSuccessWithSettings")
                    : string.Empty;
                SettingsActionInfoBar.Severity = string.IsNullOrWhiteSpace(result.Warning) ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
                SettingsActionInfoBar.Message = string.IsNullOrWhiteSpace(result.Warning)
                    ? LocalizationService.Format("Settings_RestoreSuccessFormat", result.SongsRestored, result.RunsRestored, settingsSuffix)
                    : $"{LocalizationService.Format("Settings_RestoreSuccessFormat", result.SongsRestored, result.RunsRestored, settingsSuffix)} {result.Warning}";
                SettingsActionInfoBar.Visibility = Visibility.Visible;
                SettingsActionInfoBar.IsOpen = true;
            }
            finally
            {
                RestoreBackupButton.IsEnabled = true;
                BackupDataButton.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            SettingsActionInfoBar.Severity = InfoBarSeverity.Error;
            SettingsActionInfoBar.Message = $"Could not restore backup archive: {ex.Message}";
            SettingsActionInfoBar.Visibility = Visibility.Visible;
            SettingsActionInfoBar.IsOpen = true;
        }
    }

    private async void OnOpenLogFolderClick(object sender, RoutedEventArgs e)
    {
        string? logDir = PackagedStoragePaths.ResolveOpenLogFolderPath(AppDiagnostics.Sink?.LogDirectory);
        if (string.IsNullOrWhiteSpace(logDir) || !Directory.Exists(logDir))
        {
            SettingsActionInfoBar.Severity = InfoBarSeverity.Informational;
            SettingsActionInfoBar.Message = "Diagnostic log folder has not been created yet.";
            SettingsActionInfoBar.Visibility = Visibility.Visible;
            SettingsActionInfoBar.IsOpen = true;
            return;
        }

        try
        {
            await Launcher.LaunchFolderPathAsync(logDir);
        }
        catch (Exception ex)
        {
            SettingsActionInfoBar.Severity = InfoBarSeverity.Error;
            SettingsActionInfoBar.Message = $"Could not open log folder: {ex.Message}";
            SettingsActionInfoBar.Visibility = Visibility.Visible;
            SettingsActionInfoBar.IsOpen = true;
        }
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
        catch (Exception ex)
        {
            SettingsActionInfoBar.Severity = InfoBarSeverity.Error;
            SettingsActionInfoBar.Message = $"Could not open link: {ex.Message}";
            SettingsActionInfoBar.Visibility = Visibility.Visible;
            SettingsActionInfoBar.IsOpen = true;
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
        string? noticesPath = FindThirdPartyNoticesPath();
        ThirdPartyNoticesText.Text = noticesPath is not null
            ? File.ReadAllText(noticesPath)
            : AppLinks.ReadThirdPartyNotices();
    }

    private static string? FindThirdPartyNoticesPath()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "THIRD_PARTY_NOTICES.md");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }
}
