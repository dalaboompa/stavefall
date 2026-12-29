using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Stavefall.App.Localization;
using Stavefall.App.Platform;
using Stavefall.App.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace Stavefall.App.Views;

/// <summary>Library workspace view for importing MIDI files and configuring per-song hand assignments.</summary>
public sealed partial class LibraryView : UserControl
{
    private const double StackBreakpointPx = 860.0;
    private LibraryViewModel? _boundVm;
    private bool _isStackedLayout, _languageSubscribed, _isBannerOpen;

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

    private void OnViewLoaded(object sender, RoutedEventArgs e)
    {
        if (!_languageSubscribed)
        {
            _languageSubscribed = true;
            LocalizationService.Instance.LanguageChanged += OnLocalizationLanguageChanged;
        }
    }

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
        }
        _boundVm = args.NewValue as LibraryViewModel;
        _isBannerOpen = _boundVm?.HasBanner == true;
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
            SyncInfoBarSeverity(_boundVm);
        }
    }

    private void OnViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (_languageSubscribed)
        {
            _languageSubscribed = false;
            LocalizationService.Instance.LanguageChanged -= OnLocalizationLanguageChanged;
        }
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm = null;
        }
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
        InspectorCard.MaxHeight = shouldStack ? 228.0 : double.PositiveInfinity;
        Grid.SetRow(InspectorCard, shouldStack ? 1 : 0);
        Grid.SetColumn(InspectorCard, shouldStack ? 0 : 1);
    }

    private async void OnImportMidiClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        try
        {
            FileOpenPicker picker = ViewLayoutHelpers.CreateOpenPicker(((App)Application.Current).MainWindow, PickerLocationId.MusicLibrary, "Import", ".mid", ".midi", ".musicxml", ".mxl", ".xml");
            IReadOnlyList<StorageFile>? files = await picker.PickMultipleFilesAsync();
            if (files is { Count: > 0 })
            {
                string[] paths = files.Select(static f => f.Path).Where(static p => !string.IsNullOrWhiteSpace(p)).ToArray();
                if (paths.Length > 0)
                {
                    await vm.ImportFilesAsync(paths);
                }
            }
        }
        catch (Exception ex) { vm.ReportImportError($"Could not open song file picker: {ex.Message}"); }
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
        if (ViewModel is not { HasSelectedSong: true } vm || ((App)Application.Current).MainWindow?.ViewModel.IsAnyModalOpen == true)
        {
            return;
        }
        if (await vm.CreateAutoFingeringDialogViewModelAsync() is not { } dialogVm)
        {
            return;
        }
        var dialog = new AutoFingeringDialog(dialogVm);
        if (await UiDialogGate.Shared.ShowAsync(dialog, this, LibraryGenerateFingeringsButton) == ContentDialogResult.Primary && !dialog.WasCanceled && dialogVm.Result is { } generated)
        {
            await vm.ApplyAutoFingeringResultAsync(dialogVm.SongId, generated);
        }
    }

    private void OnSongListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ViewModel is { SelectedSong: { } item } vm)
        {
            _ = vm.PracticeSongAsync(item);
        }
    }
    private void OnDragOver(object sender, DragEventArgs e) => ViewLayoutHelpers.HandleSongDragOver(e, "Import MIDI or MusicXML to Library");

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (ViewModel is not { } vm || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }
        e.Handled = true;
        try
        {
            string[] paths = await ViewLayoutHelpers.ExtractDroppedPathsAsync(e);
            if (paths.Length > 0)
            {
                await vm.ImportFilesAsync(paths);
            }
        }
        catch (Exception ex) { vm.ReportImportError($"Could not import dropped file(s): {ex.Message}"); }
    }
}
