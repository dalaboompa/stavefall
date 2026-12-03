using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Diagnostics;

namespace Stavefall.App.Views;

/// <summary>Song library view supporting OS file picker import, drag-and-drop MIDI import, and hand configuration.</summary>
public partial class LibraryView : UserControl
{
    private static readonly FilePickerFileType MidiFileFilter = new("MIDI Files") { Patterns = ["*.mid", "*.midi"] };
    private bool _isNarrowLayout, _isCompactHeightScroll, _handlersAttached;

    static LibraryView() => UiaAccessibilityHelper.EnsureInitialized();

    /// <summary>Initializes a new instance of <see cref="LibraryView"/>.</summary>
    public LibraryView()
    {
        InitializeComponent();
        AttachHandlers();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachHandlers();
        if (Bounds.Width > 0 || Bounds.Height > 0)
        {
            UpdateResponsiveLayout(Bounds.Width, Bounds.Height);
        }
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachHandlers();
        DragDropOverlayBorder.IsVisible = false;
        base.OnDetachedFromVisualTree(e);
    }

    private void AttachHandlers()
    {
        if (_handlersAttached)
        {
            return;
        }
        _handlersAttached = true;
        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        SizeChanged += OnLibrarySizeChanged;
    }

    private void DetachHandlers()
    {
        if (!_handlersAttached)
        {
            return;
        }
        _handlersAttached = false;
        RemoveHandler(DragDrop.DragEnterEvent, OnDragEnter);
        RemoveHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        RemoveHandler(DragDrop.DragOverEvent, OnDragOver);
        RemoveHandler(DragDrop.DropEvent, OnDrop);
        SizeChanged -= OnLibrarySizeChanged;
    }

    private void OnLibrarySizeChanged(object? sender, SizeChangedEventArgs e) => UpdateResponsiveLayout(e.NewSize.Width, e.NewSize.Height);

    private void UpdateResponsiveLayout(double width, double height)
    {
        if (double.IsFinite(width) && width > 0)
        {
            bool isNarrow = width < 760.0;
            if (isNarrow != _isNarrowLayout)
            {
                _isNarrowLayout = isNarrow;
                LibraryRootGrid.Margin = isNarrow ? new Thickness(12, 8, 12, 8) : new Thickness(20, 16, 20, 16);
                LibraryMasterDetailGrid.ColumnDefinitions = new ColumnDefinitions(isNarrow ? "*" : "1.6*,*");
                LibraryMasterDetailGrid.RowDefinitions = new RowDefinitions(isNarrow ? "1.15*,0.85*" : "*");
                LibraryMasterDetailGrid.ColumnSpacing = isNarrow ? 0 : 16;
                LibraryMasterDetailGrid.RowSpacing = isNarrow ? 10 : 0;
                Grid.SetRow(LibrarySongListCard, 0);
                Grid.SetColumn(LibrarySongListCard, 0);
                Grid.SetRow(LibraryInspectorCard, isNarrow ? 1 : 0);
                Grid.SetColumn(LibraryInspectorCard, isNarrow ? 0 : 1);
            }
        }

        if (double.IsFinite(width) && width > 0 && double.IsFinite(height) && height > 0)
        {
            bool compact = width < 760.0 && height < 700.0;
            if (compact != _isCompactHeightScroll)
            {
                _isCompactHeightScroll = compact;
                LibraryPageScrollViewer.VerticalScrollBarVisibility = compact ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
                LibrarySongListCard.MinHeight = compact ? 200.0 : 0.0;
                LibraryInspectorCard.MinHeight = compact ? 280.0 : 0.0;
                if (!compact)
                {
                    LibraryPageScrollViewer.Offset = Vector.Zero;
                }
            }
        }
    }

    private async void OnImportMidiClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LibraryViewModel vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } provider)
        {
            return;
        }
        try
        {
            IReadOnlyList<IStorageFile> files = await provider.OpenFilePickerAsync(
                new FilePickerOpenOptions { Title = "Import MIDI File(s)", AllowMultiple = true, FileTypeFilter = [MidiFileFilter] });
            if (files.Count == 0 || !this.IsAttachedToVisualTree() || !ReferenceEquals(DataContext, vm))
            {
                return;
            }
            await ImportStorageItemsAsync(vm, files, "file picker");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Library", "Importing MIDI file(s) from file picker failed.", ex);
            if (this.IsAttachedToVisualTree() && ReferenceEquals(DataContext, vm))
            {
                vm.ReportImportError($"Could not import MIDI file(s): {ex.Message}");
            }
        }
    }

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        bool canDrop = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        DragDropOverlayBorder.IsVisible = canDrop;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        if (!new Rect(Bounds.Size).Contains(e.GetPosition(this)))
        {
            DragDropOverlayBorder.IsVisible = false;
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        bool canDrop = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        DragDropOverlayBorder.IsVisible = canDrop;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        DragDropOverlayBorder.IsVisible = false;
        if (DataContext is not LibraryViewModel vm || !e.DataTransfer.Contains(DataFormat.File))
        {
            return;
        }
        e.Handled = true;
        if (e.DataTransfer.TryGetFiles() is { Length: > 0 } files)
        {
            await ImportStorageItemsAsync(vm, files, "dropped");
        }
    }

    private async Task ImportStorageItemsAsync(LibraryViewModel vm, IEnumerable<IStorageItem> items, string sourceLabel)
    {
        try
        {
            var paths = new List<string>();
            foreach (IStorageItem item in items)
            {
                if (item.TryGetLocalPath() is { } localPath && !string.IsNullOrWhiteSpace(localPath))
                {
                    paths.Add(localPath);
                }
            }
            if (paths.Count == 0)
            {
                return;
            }
            if (vm.UseAsyncBackgroundWork)
            {
                await vm.ImportFilesAsync(paths);
            }
            else
            {
                vm.ImportFiles(paths);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Library", $"Importing {sourceLabel} MIDI file(s) failed.", ex);
            if (this.IsAttachedToVisualTree() && ReferenceEquals(DataContext, vm))
            {
                vm.ReportImportError($"Could not import {sourceLabel} MIDI file(s): {ex.Message}");
            }
        }
    }
}
