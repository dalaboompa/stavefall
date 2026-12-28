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
using WinRT.Interop;

namespace Stavefall.App.Views;

/// <summary>Library workspace view for importing MIDI files and configuring per-song hand assignments.</summary>
public sealed partial class LibraryView : UserControl
{
    private const double StackBreakpointPx = 860.0;
    private LibraryViewModel? _boundVm;
    private bool _isStackedLayout;
    private bool _languageSubscribed;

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
    }

    private void OnLocalizationLanguageChanged()
    {
        RefreshComboBoxItemTemplate(LibrarySortComboBox);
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

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundVm is not null && e.PropertyName is nameof(LibraryViewModel.IsBannerError) or nameof(LibraryViewModel.IsBannerWarning) or nameof(LibraryViewModel.HasBanner))
        {
            SyncInfoBarSeverity(_boundVm);
        }
    }

    private void SyncInfoBarSeverity(LibraryViewModel vm)
    {
        LibraryInfoBar.Severity = vm.IsBannerError
            ? InfoBarSeverity.Error
            : vm.IsBannerWarning
                ? InfoBarSeverity.Warning
                : InfoBarSeverity.Success;
    }

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool shouldStack = e.NewSize.Width > 1.0 && e.NewSize.Width < StackBreakpointPx;
        if (shouldStack == _isStackedLayout)
        {
            return;
        }
        _isStackedLayout = shouldStack;
        if (shouldStack)
        {
            MasterColDef.Width = new GridLength(1, GridUnitType.Star);
            MasterColDef.MinWidth = 0;
            DetailColDef.Width = new GridLength(0);
            DetailColDef.MinWidth = 0;
            DetailColDef.MaxWidth = double.PositiveInfinity;
            MasterRowDef.Height = new GridLength(1, GridUnitType.Star);
            DetailRowDef.Height = new GridLength(1, GridUnitType.Auto);
            InspectorCard.MaxHeight = 228.0;
            Grid.SetRow(InspectorCard, 1);
            Grid.SetColumn(InspectorCard, 0);
        }
        else
        {
            MasterColDef.Width = new GridLength(1.5, GridUnitType.Star);
            MasterColDef.MinWidth = 280;
            DetailColDef.Width = new GridLength(1, GridUnitType.Star);
            DetailColDef.MinWidth = 290;
            DetailColDef.MaxWidth = 390;
            MasterRowDef.Height = new GridLength(1, GridUnitType.Star);
            DetailRowDef.Height = GridLength.Auto;
            InspectorCard.MaxHeight = double.PositiveInfinity;
            Grid.SetRow(InspectorCard, 0);
            Grid.SetColumn(InspectorCard, 1);
        }
    }

    private async void OnImportMidiClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.MusicLibrary,
                CommitButtonText = "Import"
            };
            picker.FileTypeFilter.Add(".mid");
            picker.FileTypeFilter.Add(".midi");
            picker.FileTypeFilter.Add(".musicxml");
            picker.FileTypeFilter.Add(".mxl");
            picker.FileTypeFilter.Add(".xml");

            if (((App)Application.Current).MainWindow is { } window)
            {
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            }

            IReadOnlyList<StorageFile>? files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0)
            {
                return;
            }
            string[] paths = files.Select(static f => f.Path).Where(static p => !string.IsNullOrWhiteSpace(p)).ToArray();
            if (paths.Length > 0)
            {
                await vm.ImportFilesAsync(paths);
            }
        }
        catch (Exception ex)
        {
            vm.ReportImportError($"Could not open song file picker: {ex.Message}");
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

    private void OnGenerateFingeringsClick(object sender, RoutedEventArgs e)
        => _ = OpenAutoFingeringDialogAsync();

    /// <summary>Opens the native WinUI 3 <see cref="AutoFingeringDialog"/> for the currently selected song.</summary>
    internal async Task OpenAutoFingeringDialogAsync()
    {
        if (ViewModel is not { HasSelectedSong: true } vm)
        {
            return;
        }
        if (((App)Application.Current).MainWindow?.ViewModel.IsAnyModalOpen == true)
        {
            return;
        }

        AutoFingeringDialogViewModel? dialogVm = await vm.CreateAutoFingeringDialogViewModelAsync();
        if (dialogVm is null)
        {
            return;
        }

        var dialog = new AutoFingeringDialog(dialogVm);
        ContentDialogResult? result = await UiDialogGate.Shared.ShowAsync(dialog, this);
        if (result == ContentDialogResult.Primary && !dialog.WasCanceled && dialogVm.Result is { } generated)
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

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Import MIDI or MusicXML to Library";
            e.DragUIOverride.IsCaptionVisible = true;
            e.Handled = true;
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (ViewModel is not { } vm || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }
        e.Handled = true;
        try
        {
            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            string[] paths = items.OfType<StorageFile>()
                .Select(static f => f.Path)
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .ToArray();
            if (paths.Length > 0)
            {
                await vm.ImportFilesAsync(paths);
            }
        }
        catch (Exception ex)
        {
            vm.ReportImportError($"Could not import dropped file(s): {ex.Message}");
        }
    }
}
