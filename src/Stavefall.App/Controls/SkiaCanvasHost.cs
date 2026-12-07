using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;
using SkiaSharp.Views.Windows;

namespace Stavefall.App.Controls;

/// <summary>
/// Shared WinUI 3 SkiaSharp canvas host backed by XAML-synchronized <see cref="SKXamlCanvas"/> for tear-free,
/// glitch-free layout/view-mode transitions (with opt-in GPU <see cref="SKSwapChainPanel"/> via
/// <c>STAVEFALL_GPU_CANVAS=1</c>).
/// </summary>
public abstract class SkiaCanvasHost : UserControl
{
    private static readonly bool UseGpuSwapChain =
        string.Equals(Environment.GetEnvironmentVariable("STAVEFALL_GPU_CANVAS"), "1", StringComparison.Ordinal)
        && !string.Equals(Environment.GetEnvironmentVariable("STAVEFALL_SOFTWARE_CANVAS"), "1", StringComparison.Ordinal);

    private readonly Grid _hostGrid = new() { Background = new SolidColorBrush(Colors.Transparent) };
    private SKSwapChainPanel? _gpuPanel;
    private SKXamlCanvas? _cpuCanvas;
    private bool _pendingPostResizeInvalidate;
    private bool _disposed;

    /// <summary>Initializes a new instance of <see cref="SkiaCanvasHost"/>.</summary>
    protected SkiaCanvasHost()
    {
        Content = _hostGrid;
        InitializeSurfaceHost();
        Loaded += OnHostLoaded;
        Unloaded += OnHostUnloaded;
        SizeChanged += OnHostSizeChanged;
    }

    /// <summary>Gets a value indicating whether the GPU <see cref="SKSwapChainPanel"/> backend is active.</summary>
    public bool IsHardwareAccelerated => _gpuPanel is not null;

    /// <summary>Requests a fresh paint of the underlying Skia canvas.</summary>
    public void InvalidateVisual()
    {
        if (_disposed)
        {
            return;
        }
        if (_gpuPanel is not null)
        {
            _gpuPanel.Invalidate();
        }
        else
        {
            _cpuCanvas?.Invalidate();
        }
    }

    /// <summary>Invoked on every paint cycle with logical DIP dimensions and DPI-scaled <paramref name="canvas"/>.</summary>
    protected abstract void OnDrawSkiaFrame(SKCanvas canvas, float logicalWidth, float logicalHeight, GRContext? grContext);

    /// <summary>Invoked when the control is unloaded from the visual tree.</summary>
    protected virtual void OnHostCleanup()
    {
    }

    private void InitializeSurfaceHost()
    {
        if (UseGpuSwapChain)
        {
            try
            {
                var panel = new SKSwapChainPanel
                {
                    EnableRenderLoop = false,
                    DrawInBackground = false,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };
                panel.PaintSurface += OnGpuPaintSurface;
                panel.SizeChanged += OnGpuPanelSizeChanged;
                _gpuPanel = panel;
                _hostGrid.Children.Add(panel);
                return;
            }
            catch
            {
                _gpuPanel = null;
            }
        }

        var cpu = new SKXamlCanvas
        {
            IgnorePixelScaling = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        cpu.PaintSurface += OnCpuPaintSurface;
        _cpuCanvas = cpu;
        _hostGrid.Children.Add(cpu);
    }

    private void OnGpuPaintSurface(object? sender, SKPaintGLSurfaceEventArgs e)
    {
        if (_disposed || e.Surface is null)
        {
            return;
        }
        RenderScaled(e.Surface.Canvas, e.BackendRenderTarget.Width, e.BackendRenderTarget.Height, e.Surface.Context as GRContext);
    }

    private void OnCpuPaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        if (_disposed || e.Surface is null)
        {
            return;
        }
        RenderScaled(e.Surface.Canvas, e.Info.Width, e.Info.Height, grContext: null);
    }

    private void RenderScaled(SKCanvas canvas, int pixelWidth, int pixelHeight, GRContext? grContext)
    {
        if (pixelWidth <= 1 || pixelHeight <= 1)
        {
            return;
        }
        double rawScale = _gpuPanel is not null && _gpuPanel.ContentsScale > 0.1
            ? _gpuPanel.ContentsScale
            : _cpuCanvas is not null && _cpuCanvas.Dpi > 0.1
                ? _cpuCanvas.Dpi
                : (XamlRoot?.RasterizationScale ?? 1.0);
        float scale = (float)rawScale;
        if (!float.IsFinite(scale) || scale <= 0.1f)
        {
            scale = 1f;
        }

        // Always derive logical coordinates uniformly from the backing surface size and DPI scale so
        // transient layout/swapchain resizes never distort or stretch the frame anamorphically.
        float logicalW = pixelWidth / scale;
        float logicalH = pixelHeight / scale;

        canvas.Save();
        canvas.Scale(scale, scale);
        OnDrawSkiaFrame(canvas, logicalW, logicalH, grContext);
        canvas.Restore();

        if (_gpuPanel is not null && ActualWidth > 1.0 && ActualHeight > 1.0)
        {
            int expectedW = (int)Math.Round(ActualWidth * scale);
            int expectedH = (int)Math.Round(ActualHeight * scale);
            if ((Math.Abs(pixelWidth - expectedW) > 2 || Math.Abs(pixelHeight - expectedH) > 2)
                && !_pendingPostResizeInvalidate
                && DispatcherQueue is { } queue)
            {
                _pendingPostResizeInvalidate = true;
                _ = queue.TryEnqueue(() =>
                {
                    _pendingPostResizeInvalidate = false;
                    InvalidateVisual();
                });
            }
        }
    }

    private void OnHostLoaded(object sender, RoutedEventArgs e) => InvalidateVisual();

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // For SKSwapChainPanel, let the panel's own SizeChanged handler resize its ANGLE EGL surface first
        // instead of painting prematurely into the previous swapchain buffer.
        if (_cpuCanvas is not null)
        {
            _cpuCanvas.Invalidate();
        }
    }

    private void OnGpuPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_disposed || _gpuPanel is null || e.NewSize.Width <= 1.0 || e.NewSize.Height <= 1.0)
        {
            return;
        }
        _gpuPanel.Invalidate();
    }

    private void OnHostUnloaded(object sender, RoutedEventArgs e) => OnHostCleanup();

    /// <summary>Detaches surface event handlers and marks the host disposed.</summary>
    protected void DisposeHost()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Loaded -= OnHostLoaded;
        Unloaded -= OnHostUnloaded;
        SizeChanged -= OnHostSizeChanged;
        if (_gpuPanel is not null)
        {
            _gpuPanel.PaintSurface -= OnGpuPaintSurface;
            _gpuPanel.SizeChanged -= OnGpuPanelSizeChanged;
        }
        if (_cpuCanvas is not null)
        {
            _cpuCanvas.PaintSurface -= OnCpuPaintSurface;
        }
        OnHostCleanup();
    }
}
