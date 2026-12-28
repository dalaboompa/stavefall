using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.ViewManagement;

namespace Stavefall.App.Platform;

/// <summary>Tracks Windows touch-keyboard (<see cref="InputPane"/>) occlusion and pads a target <see cref="ScrollViewer"/>.</summary>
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
        if (hwnd == IntPtr.Zero)
            return;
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

    private void OnInputPaneShowing(InputPane sender, InputPaneVisibilityEventArgs args)
    {
        if (!_disposed)
            _scrollViewer.Padding = new Thickness(_basePadding.Left, _basePadding.Top, _basePadding.Right, _basePadding.Bottom + Math.Max(0.0, args.OccludedRect.Height));
    }

    private void OnInputPaneHiding(InputPane sender, InputPaneVisibilityEventArgs args)
    {
        if (!_disposed)
            _scrollViewer.Padding = _basePadding;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_inputPane is not null)
        {
            _inputPane.Showing -= OnInputPaneShowing;
            _inputPane.Hiding -= OnInputPaneHiding;
            _inputPane = null;
        }
    }
}
