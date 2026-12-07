using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.ViewManagement;

namespace Stavefall.App.Platform;

/// <summary>
/// Tracks Windows touch-keyboard (<see cref="InputPane"/>) occlusion for Desktop WinUI 3 windows using
/// <see cref="InputPaneInterop.GetForWindow(IntPtr)"/> and pads a target <see cref="ScrollViewer"/> so focused inputs stay visible.
/// </summary>
internal sealed class WinUiInputPaneController : IDisposable
{
    private readonly ScrollViewer _scrollViewer;
    private readonly Thickness _basePadding;
    private InputPane? _inputPane;
    private bool _disposed;

    internal static WinUiInputPaneController TryAttach(IntPtr hwnd, ScrollViewer scrollViewer) => new(scrollViewer, hwnd);

    internal WinUiInputPaneController(ScrollViewer scrollViewer, IntPtr hwnd)
    {
        _scrollViewer = scrollViewer ?? throw new ArgumentNullException(nameof(scrollViewer));
        _basePadding = scrollViewer.Padding;
        if (hwnd != IntPtr.Zero)
        {
            try
            {
                _inputPane = InputPaneInterop.GetForWindow(hwnd);
                _inputPane.Showing += OnInputPaneShowing;
                _inputPane.Hiding += OnInputPaneHiding;
            }
            catch
            {
                _inputPane = null;
            }
        }
    }

    private void OnInputPaneShowing(InputPane sender, InputPaneVisibilityEventArgs args)
    {
        if (_disposed)
        {
            return;
        }
        double occludedHeight = args.OccludedRect.Height;
        _scrollViewer.Padding = new Thickness(
            _basePadding.Left,
            _basePadding.Top,
            _basePadding.Right,
            _basePadding.Bottom + Math.Max(0.0, occludedHeight));
    }

    private void OnInputPaneHiding(InputPane sender, InputPaneVisibilityEventArgs args)
    {
        if (!_disposed)
        {
            _scrollViewer.Padding = _basePadding;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_inputPane is not null)
        {
            _inputPane.Showing -= OnInputPaneShowing;
            _inputPane.Hiding -= OnInputPaneHiding;
            _inputPane = null;
        }
    }
}
