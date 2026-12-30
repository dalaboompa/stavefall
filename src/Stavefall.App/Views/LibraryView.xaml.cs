using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Stavefall.App.Localization;
using Stavefall.App.Platform;
using Stavefall.App.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Stavefall.App.Views;

/// <summary>Library workspace view for importing MIDI files and configuring per-song hand assignments.</summary>
public sealed partial class LibraryView : UserControl
{
    private const double StackBreakpointPx = 860.0;
    private LibraryViewModel? _boundVm;
    private bool _isStackedLayout, _languageSubscribed, _isBannerOpen, _isImporting, _isOpeningAutoFingeringDialog;

    /// <summary>Initializes a new instance of <see cref="LibraryView"/>.</summary>
    public LibraryView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnViewLoaded;
        SizeChanged += OnViewSizeChanged;
        Unloaded += OnViewUnloaded;
    }

    private LibraryViewModel? ViewModel => DataContext as LibraryViewModel;

    private void AttachViewModel(LibraryViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
        {
            return;
        }
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
        }
        _boundVm = vm;
        _isBannerOpen = _boundVm?.HasBanner == true;
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
            SyncInfoBarSeverity(_boundVm);
        }
    }

    private void OnViewLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as LibraryViewModel);
        if (!_languageSubscribed)
        {
            _languageSubscribed = true;
            LocalizationService.Instance.LanguageChanged += OnLocalizationLanguageChanged;
        }
    }

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) =>
        AttachViewModel(args.NewValue as LibraryViewModel);

    private void OnViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (_languageSubscribed)
        {
            _languageSubscribed = false;
            LocalizationService.Instance.LanguageChanged -= OnLocalizationLanguageChanged;
        }
        AttachViewModel(null);
        _isBannerOpen = false;
    }

    private void OnLocalizationLanguageChanged() => ViewLayoutHelpers.RefreshComboBoxItemTemplate(LibrarySortComboBox);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundVm is null)
        {
            return;
        }
        if (e.PropertyName is nameof(LibraryViewModel.IsBannerError) or nameof(LibraryViewModel.IsBannerWarning) or nameof(LibraryViewModel.HasBanner))
        {
            SyncInfoBarSeverity(_boundVm);
            if (e.PropertyName == nameof(LibraryViewModel.HasBanner) && !_boundVm.HasBanner)
            {
                _isBannerOpen = false;
            }
        }
        if (e.PropertyName == nameof(LibraryViewModel.BannerNotificationVersion) && _boundVm.HasBanner)
        {
            bool wasAlreadyOpen = _isBannerOpen;
            _isBannerOpen = true;
            InfoBarSeverity severity = _boundVm.IsBannerError ? InfoBarSeverity.Error : _boundVm.IsBannerWarning ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
            ViewLayoutHelpers.AnnounceInfoBarUpdate(
                LibraryInfoBar,
                severity,
                _boundVm.BannerTitle,
                _boundVm.BannerMessage,
                "StavefallLibraryNotice",
                wasAlreadyOpen);
        }
    }

    private void SyncInfoBarSeverity(LibraryViewModel vm) =>
        LibraryInfoBar.Severity = vm.IsBannerError ? InfoBarSeverity.Error : vm.IsBannerWarning ? InfoBarSeverity.Warning : InfoBarSeverity.Success;

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool shouldStack = e.NewSize.Width > 1.0 && e.NewSize.Width < StackBreakpointPx;
        if (shouldStack)
        {
            InspectorCard.MaxHeight = e.NewSize.Height > 1.0
                ? Math.Clamp(e.NewSize.Height * 0.45, 220.0, 420.0)
                : 240.0;
        }
        if (shouldStack == _isStackedLayout)
        {
            return;
        }
        _isStackedLayout = shouldStack;
        MasterColDef.Width = new GridLength(shouldStack ? 1 : 1.5, GridUnitType.Star);
        MasterColDef.MinWidth = shouldStack ? 0 : 280;
        DetailColDef.Width = shouldStack ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        DetailColDef.MinWidth = shouldStack ? 0 : 290;
        DetailColDef.MaxWidth = shouldStack ? double.PositiveInfinity : 390;
        MasterRowDef.Height = new GridLength(1, GridUnitType.Star);
        DetailRowDef.Height = GridLength.Auto;
        if (!shouldStack)
        {
            InspectorCard.MaxHeight = double.PositiveInfinity;
        }
        Grid.SetRow(InspectorCard, shouldStack ? 1 : 0);
        Grid.SetColumn(InspectorCard, shouldStack ? 0 : 1);
    }

    private async void OnImportMidiClick(object sender, RoutedEventArgs e)
    {
        if (_isImporting || ViewModel is not { } vm || ((App)Application.Current).MainWindow is not { } window)
        {
            return;
        }
        _isImporting = true;
        ImportMidiButton.IsEnabled = false;
        try
        {
            FileOpenPicker picker = ViewLayoutHelpers.CreateOpenPicker(
                window,
                PickerLocationId.MusicLibrary,
                LocalizationService.GetString("Library_ImportPickerCommit"),
                ".mid",
                ".midi",
                ".musicxml",
                ".mxl",
                ".xml");
            IReadOnlyList<PickFileResult>? files = await picker.PickMultipleFilesAsync();
            if (files is { Count: > 0 })
            {
                string[] paths = files.Select(static f => f.Path).Where(static p => !string.IsNullOrWhiteSpace(p)).ToArray();
                if (paths.Length > 0)
                {
                    await vm.ImportFilesAsync(paths);
                }
            }
        }
        catch (Exception ex)
        {
            vm.ReportImportError(LocalizationService.Format("Library_ImportErrorPickerFormat", ex.Message));
        }
        finally
        {
            _isImporting = false;
            if (IsLoaded)
            {
                ImportMidiButton.IsEnabled = true;
            }
        }
    }

    private async void OnRemoveSongClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { SelectedSong: { } song } vm)
        {
            return;
        }
        var confirm = new ContentDialog
        {
            Title = LocalizationService.GetString("Dialog_RemoveSong_Title"),
            Content = LocalizationService.Format("Dialog_RemoveSong_BodyFormat", song.Title),
            PrimaryButtonText = LocalizationService.GetString("Dialog_RemoveSong_Primary"),
            CloseButtonText = LocalizationService.GetString("Dialog_RemoveSong_Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        AutomationProperties.SetAutomationId(confirm, "RemoveSongConfirmDialog");
        if (await UiDialogGate.Shared.ShowAsync(confirm, this, RemoveSongButton) == ContentDialogResult.Primary
            && IsLoaded
            && ReferenceEquals(ViewModel, vm)
            && vm.RemoveSelectedSongCommand.CanExecute(null))
        {
            vm.RemoveSelectedSongCommand.Execute(null);
        }
    }

    private void OnInfoBarCloseClick(InfoBar sender, object args)
    {
        if (ViewModel is { } vm && vm.DismissBannerCommand.CanExecute(null))
        {
            vm.DismissBannerCommand.Execute(null);
        }
    }

    private void OnSearchTextBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && ViewModel is { HasSearchQuery: true } vm)
        {
            vm.ClearSearchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnInlinePracticeClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LibrarySongItemViewModel item } && ViewModel is { } vm)
        {
            _ = vm.PracticeSongAsync(item);
        }
    }

    private void OnGenerateFingeringsClick(object sender, RoutedEventArgs e) => _ = OpenAutoFingeringDialogAsync();

    internal async Task OpenAutoFingeringDialogAsync()
    {
        if (_isOpeningAutoFingeringDialog || ViewModel is not { HasSelectedSong: true } vm || ((App)Application.Current).MainWindow?.ViewModel.IsAnyModalOpen == true)
        {
            return;
        }
        _isOpeningAutoFingeringDialog = true;
        try
        {
            if (await vm.CreateAutoFingeringDialogViewModelAsync() is not { } dialogVm || !IsLoaded)
            {
                return;
            }
            var dialog = new AutoFingeringDialog(dialogVm);
            if (await UiDialogGate.Shared.ShowAsync(dialog, this, LibraryGenerateFingeringsButton) == ContentDialogResult.Primary && !dialog.WasCanceled && dialogVm.Result is { } generated)
            {
                await vm.ApplyAutoFingeringResultAsync(dialogVm.SongId, generated);
            }
        }
        finally
        {
            _isOpeningAutoFingeringDialog = false;
        }
    }

    private void OnSongListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ViewModel is { SelectedSong: { } item } vm)
        {
            _ = vm.PracticeSongAsync(item);
        }
    }

    private void OnSongListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ViewModel is { SelectedSong: { } item } vm)
        {
            e.Handled = true;
            _ = vm.PracticeSongAsync(item);
        }
    }

    private void OnDragOver(object sender, DragEventArgs e) =>
        ViewLayoutHelpers.HandleSongDragOver(e, LocalizationService.GetString("Library_DragDropCaption"));

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (ViewModel is not { } vm || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }
        e.Handled = true;
        DragOperationDeferral deferral = e.GetDeferral();
        try
        {
            string[] paths = await ViewLayoutHelpers.ExtractDroppedPathsAsync(e);
            if (paths.Length > 0)
            {
                await vm.ImportFilesAsync(paths);
            }
        }
        catch (Exception ex)
        {
            vm.ReportImportError(LocalizationService.Format("Library_ImportErrorDropFormat", ex.Message));
        }
        finally
        {
            deferral.Complete();
        }
    }
}
