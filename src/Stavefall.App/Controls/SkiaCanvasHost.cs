using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;
using SkiaSharp.Views.Windows;
using Stavefall.Core.Diagnostics;

namespace Stavefall.App.Controls;

/// <summary>
/// Shared WinUI 3 SkiaSharp canvas host backed by XAML-synchronized <see cref="SKXamlCanvas"/> for tear-free,
/// glitch-free layout/view-mode transitions (with opt-in GPU <see cref="SKSwapChainPanel"/> via
/// <c>STAVEFALL_GPU_CANVAS=1</c> and bounded resize retries / automatic CPU fallback).
/// </summary>
public abstract class SkiaCanvasHost : UserControl
{
    internal const int MaxPostResizeRetries = 3;
    private const int MaxConsecutiveGpuNullSurfaces = 3;

    private static readonly bool UseGpuSwapChain =
        string.Equals(Environment.GetEnvironmentVariable("STAVEFALL_GPU_CANVAS"), "1", StringComparison.Ordinal)
        && !string.Equals(Environment.GetEnvironmentVariable("STAVEFALL_SOFTWARE_CANVAS"), "1", StringComparison.Ordinal);

    private readonly Grid _hostGrid = new()
    {
        Background = new SolidColorBrush(Colors.Transparent)
    };
    private SKSwapChainPanel? _gpuPanel;
    private SKXamlCanvas? _cpuCanvas;
    private bool _pendingPostResizeInvalidate;
    private int _postResizeRetryCount;
    private int _lastExpectedPixelWidth;
    private int _lastExpectedPixelHeight;
    private int _gpuNullSurfaceCount;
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

    internal static bool ShouldSchedulePostResizeRetry(
        int pixelWidth,
        int pixelHeight,
        int expectedWidth,
        int expectedHeight,
        int retryCount,
        bool isPending) =>
        !isPending
        && retryCount < MaxPostResizeRetries
        && (Math.Abs(pixelWidth - expectedWidth) > 2 || Math.Abs(pixelHeight - expectedHeight) > 2);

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
            catch (Exception ex)
            {
                AppLog.Warn("SkiaCanvasHost", "GPU SKSwapChainPanel initialization failed; falling back to software SKXamlCanvas.", ex);
                _gpuPanel = null;
            }
        }

        AttachCpuCanvas();
    }

    private void AttachCpuCanvas()
    {
        if (_cpuCanvas is not null)
        {
            return;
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

    private void FallbackToCpuCanvas()
    {
        if (_disposed || _cpuCanvas is not null)
        {
            return;
        }
        if (_gpuPanel is not null)
        {
            _gpuPanel.PaintSurface -= OnGpuPaintSurface;
            _gpuPanel.SizeChanged -= OnGpuPanelSizeChanged;
            _hostGrid.Children.Remove(_gpuPanel);
            _gpuPanel = null;
        }
        _pendingPostResizeInvalidate = false;
        _postResizeRetryCount = 0;
        _gpuNullSurfaceCount = 0;
        AttachCpuCanvas();
        if (DispatcherQueue is { } queue)
        {
            _ = queue.TryEnqueue(InvalidateVisual);
        }
        else
        {
            InvalidateVisual();
        }
    }

    private void OnGpuPaintSurface(object? sender, SKPaintGLSurfaceEventArgs e)
    {
        if (_disposed)
        {
            return;
        }
        if (e.Surface is null)
        {
            if (++_gpuNullSurfaceCount >= MaxConsecutiveGpuNullSurfaces)
            {
                AppLog.Warn("SkiaCanvasHost", "GPU SKSwapChainPanel returned repeated null surfaces; falling back to software SKXamlCanvas.");
                FallbackToCpuCanvas();
            }
            return;
        }
        _gpuNullSurfaceCount = 0;
        try
        {
            RenderScaled(e.Surface.Canvas, e.BackendRenderTarget.Width, e.BackendRenderTarget.Height, e.Surface.Context as GRContext);
        }
        catch (Exception ex)
        {
            AppLog.Warn("SkiaCanvasHost", "GPU SKSwapChainPanel paint failed; falling back to software SKXamlCanvas.", ex);
            FallbackToCpuCanvas();
        }
    }

    private void OnCpuPaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        if (!_disposed && e.Surface is not null)
        {
            RenderScaled(e.Surface.Canvas, e.Info.Width, e.Info.Height, grContext: null);
        }
    }

    private void RenderScaled(SKCanvas canvas, int pixelWidth, int pixelHeight, GRContext? grContext)
    {
        if (pixelWidth <= 1 || pixelHeight <= 1)
        {
            return;
        }
        double rawScale = _gpuPanel is { ContentsScale: > 0.1 }
            ? _gpuPanel.ContentsScale
            : _cpuCanvas is { Dpi: > 0.1 } ? _cpuCanvas.Dpi : (XamlRoot?.RasterizationScale ?? 1.0);
        float scale = double.IsFinite(rawScale) && rawScale > 0.1 ? (float)rawScale : 1f;

        canvas.Save();
        canvas.Scale(scale, scale);
        OnDrawSkiaFrame(canvas, pixelWidth / scale, pixelHeight / scale, grContext);
        canvas.Restore();

        if (_gpuPanel is not null && ActualWidth > 1.0 && ActualHeight > 1.0)
        {
            int expectedW = (int)Math.Round(ActualWidth * scale);
            int expectedH = (int)Math.Round(ActualHeight * scale);
            if (expectedW != _lastExpectedPixelWidth || expectedH != _lastExpectedPixelHeight)
            {
                _lastExpectedPixelWidth = expectedW;
                _lastExpectedPixelHeight = expectedH;
                _postResizeRetryCount = 0;
            }
            if (ShouldSchedulePostResizeRetry(pixelWidth, pixelHeight, expectedW, expectedH, _postResizeRetryCount, _pendingPostResizeInvalidate)
                && DispatcherQueue is { } queue)
            {
                _postResizeRetryCount++;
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

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e) => _cpuCanvas?.Invalidate();

    private void OnGpuPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_disposed && _gpuPanel is not null && e.NewSize.Width > 1.0 && e.NewSize.Height > 1.0)
        {
            _postResizeRetryCount = 0;
            _gpuPanel.Invalidate();
        }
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
