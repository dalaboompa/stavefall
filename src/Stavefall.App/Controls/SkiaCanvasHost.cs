using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;
using SkiaSharp.Views.Windows;

namespace Stavefall.App.Controls;

/// <summary>
/// Shared WinUI 3 SkiaSharp canvas host backed by GPU-accelerated <see cref="SKSwapChainPanel"/> (ANGLE / VSync) with
/// automatic fallback to CPU <see cref="SKXamlCanvas"/> when <c>STAVEFALL_SOFTWARE_CANVAS=1</c> or GPU init fails.
/// </summary>
public abstract class SkiaCanvasHost : UserControl
{
    private static readonly bool PreferSoftwareCanvas =
        string.Equals(Environment.GetEnvironmentVariable("STAVEFALL_SOFTWARE_CANVAS"), "1", StringComparison.Ordinal);

    private readonly Grid _hostGrid = new() { Background = new SolidColorBrush(Colors.Transparent) };
    private SKSwapChainPanel? _gpuPanel;
    private SKXamlCanvas? _cpuCanvas;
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
        if (!PreferSoftwareCanvas)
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
        float scale = (float)(XamlRoot?.RasterizationScale ?? 1.0);
        if (!float.IsFinite(scale) || scale <= 0.1f)
        {
            scale = 1f;
        }
        float logicalW = (float)ActualWidth > 1f ? (float)ActualWidth : pixelWidth / scale;
        float logicalH = (float)ActualHeight > 1f ? (float)ActualHeight : pixelHeight / scale;

        canvas.Save();
        canvas.Scale(pixelWidth / logicalW, pixelHeight / logicalH);
        OnDrawSkiaFrame(canvas, logicalW, logicalH, grContext);
        canvas.Restore();
    }

    private void OnHostLoaded(object sender, RoutedEventArgs e) => InvalidateVisual();

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e) => InvalidateVisual();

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
        }
        if (_cpuCanvas is not null)
        {
            _cpuCanvas.PaintSurface -= OnCpuPaintSurface;
        }
        OnHostCleanup();
    }
}
