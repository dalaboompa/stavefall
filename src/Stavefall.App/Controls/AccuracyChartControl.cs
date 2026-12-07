using System.Globalization;
using SkiaSharp;
using Stavefall.App.Theming;
using Stavefall.Core.Models;

namespace Stavefall.App.Controls;

/// <summary>Pure Skia zero-per-frame-allocation line and area chart renderer displaying practice accuracy over time.</summary>
public sealed class AccuracyChartRenderer : IDisposable
{
    private static readonly float[] GridPercents = [0f, 25f, 50f, 75f, 100f];
    private static readonly string[] GridLabels = ["0%", "25%", "50%", "75%", "100%"];

    private readonly Action? _onInvalidate;
    private readonly SkiaRenderCache.SkiaSurfaceCache _surfaceCache = new();
    private readonly SkiaRenderCache.SurfaceRecorder _recordChart;
    private readonly Lock _drawSync = new();

    private double[] _accuracies = [];
    private float[] _pointsX = [], _pointsY = [];
    private int _pointCount, _dataVersion, _cachedPathVersion = -1;
    private float _cachedPathW = -1f, _cachedPathH = -1f;
    private double? _bestScore;
    private string? _firstDateLabel, _lastDateLabel;
    private bool _isDarkTheme, _resourcesReady;
    private CanvasTheme _theme = CanvasTheme.Light;
    private ContrastColors? _contrast;

    private SkiaRenderCache.SkiaPaintBundle? _paints;
    private SKFont? _axisFont, _emptyFont;
    private SKPaint? _linePaint, _bestLinePaint;
    private SKPathEffect? _bestDashEffect;
    private SKPath? _linePath, _areaPath;
    private SkiaRenderCache.CachedTextBlob[] _yAxisBlobs = [];
    private SkiaRenderCache.CachedTextBlob _emptyBlob, _firstDateBlob, _lastDateBlob;

    /// <summary>Initializes a new instance of <see cref="AccuracyChartRenderer"/>.</summary>
    public AccuracyChartRenderer(Action? onInvalidate = null)
    {
        _onInvalidate = onInvalidate;
        _recordChart = RecordChartSurface;
    }

    private void InvalidateVisual() => _onInvalidate?.Invoke();

    /// <summary>Gets or sets a value indicating whether the chart renders using dark theme colors.</summary>
    public bool IsDarkTheme
    {
        get
        {
            lock (_drawSync)
            {
                return _isDarkTheme;
            }
        }
        set
        {
            bool changed;
            lock (_drawSync)
            {
                changed = _isDarkTheme != value;
                if (changed)
                {
                    _isDarkTheme = value;
                    _theme = CanvasTheme.For(value, _contrast);
                    _surfaceCache.InvalidateImageOnly();
                }
            }
            if (changed)
            {
                InvalidateVisual();
            }
        }
    }

    /// <summary>Gets or sets the Windows contrast theme colours, or <see langword="null"/> to use the designed themes.</summary>
    public ContrastColors? Contrast
    {
        get
        {
            lock (_drawSync)
            {
                return _contrast;
            }
        }
        set
        {
            bool changed;
            lock (_drawSync)
            {
                changed = !Equals(_contrast, value);
                if (changed)
                {
                    _contrast = value;
                    _theme = CanvasTheme.For(_isDarkTheme, value);
                    _surfaceCache.InvalidateImageOnly();
                }
            }
            if (changed)
            {
                InvalidateVisual();
            }
        }
    }

    /// <summary>Updates the chart series from chronological practice runs and optional best-score benchmark.</summary>
    public void SetRuns(IReadOnlyList<PracticeRunResult> chronologicalRuns, double? bestScore)
    {
        ArgumentNullException.ThrowIfNull(chronologicalRuns);
        lock (_drawSync)
        {
            int count = chronologicalRuns.Count;
            if (_accuracies.Length < count)
            {
                int newLen = Math.Max(count, 16);
                _accuracies = new double[newLen];
                _pointsX = new float[newLen];
                _pointsY = new float[newLen];
            }

            for (int i = 0; i < count; i++)
            {
                _accuracies[i] = Math.Clamp(chronologicalRuns[i].AccuracyPercent, 0.0, 100.0);
            }
            _pointCount = count;
            _dataVersion++;
            _surfaceCache.InvalidateImageOnly();
            _bestScore = bestScore.HasValue ? Math.Clamp(bestScore.Value, 0.0, 100.0) : null;
            _firstDateLabel = count > 0 ? chronologicalRuns[0].CompletedUtc.ToLocalTime().ToString("MM/dd HH:mm", CultureInfo.CurrentCulture) : null;
            _lastDateLabel = count > 1 ? chronologicalRuns[count - 1].CompletedUtc.ToLocalTime().ToString("MM/dd HH:mm", CultureInfo.CurrentCulture) : null;
            RebuildDataBlobsIfReady();
        }

        InvalidateVisual();
    }

    /// <summary>Releases offscreen cached chart bitmap images when the control is hidden or inactive.</summary>
    public void ReleaseCachedImages()
    {
        lock (_drawSync)
        {
            _surfaceCache.Invalidate();
        }
    }

    /// <inheritdoc />
    public void Dispose() => DisposeResources();

    internal void DrawFrame(SKCanvas canvas, float width, float height)
    {
        if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 2f || height <= 2f)
        {
            return;
        }
        lock (_drawSync)
        {
            EnsureResources();
            if (!_surfaceCache.TryDraw(canvas, 0f, 0f, width, height, _isDarkTheme, _dataVersion, _theme, out _, out float scaleY, scaleCanvas: true, _recordChart))
            {
                RenderChartCore(canvas, width, height, scaleY);
            }
        }
    }

    private void RecordChartSurface(SKCanvas canvas, float width, float height, int pxW, int pxH, float scaleX, float scaleY)
        => RenderChartCore(canvas, width, height, scaleY);

    private void RenderChartCore(SKCanvas canvas, float width, float height, float scaleY)
    {
        SkiaRenderCache.SkiaPaintBundle p = _paints!;
        p.FillAa.Color = _theme.Color(0xFF242424, 0xFFF6F7F9);
        canvas.DrawRoundRect(new SKRect(0f, 0f, width, height), 4f, 4f, p.FillAa);
        p.StrokeAa.Color = _theme.Color(0xFF383838, 0xFFE2E5EB);
        p.StrokeAa.StrokeWidth = 1f;
        canvas.DrawRoundRect(new SKRect(0.5f, 0.5f, width - 0.5f, height - 0.5f), 4f, 4f, p.StrokeAa);

        const float plotLeft = 48f, plotTop = 20f;
        float plotRight = Math.Max(plotLeft + 10f, width - 18f), plotBottom = Math.Max(plotTop + 10f, height - 26f);
        float plotWidth = plotRight - plotLeft, plotHeight = plotBottom - plotTop;

        p.FillSharp.Color = _theme.Color(0xFF303030, 0xFFE8EBF0);
        SKColor axisColor = _theme.Color(0xFFC5C5C5, 0xFF616161);
        int gridStrokePx = SkiaRenderCache.ComputeSnappedStrokePx(scaleY, 1f);

        for (int i = 0; i < GridPercents.Length; i++)
        {
            float y = plotBottom - (GridPercents[i] / 100f * plotHeight);
            SkiaRenderCache.DrawSnappedHorizontalBar(canvas, plotLeft, plotRight, y, gridStrokePx, p.FillSharp);
            if ((uint)i < (uint)_yAxisBlobs.Length && _yAxisBlobs[i].Blob is not null)
            {
                p.FillAa.Color = axisColor;
                canvas.DrawText(_yAxisBlobs[i].Blob, Math.Max(4f, plotLeft - _yAxisBlobs[i].Width - 8f), y - _yAxisBlobs[i].MidY, p.FillAa);
            }
        }

        if (_pointCount <= 0)
        {
            if (_emptyBlob.Blob is not null)
            {
                p.FillAa.Color = axisColor;
                canvas.DrawText(_emptyBlob.Blob, Math.Max(4f, width * 0.5f - _emptyBlob.MidX), height * 0.5f - _emptyBlob.MidY, p.FillAa);
            }

            return;
        }

        if (_bestScore.HasValue)
        {
            float bestY = plotBottom - ((float)(_bestScore.Value / 100.0) * plotHeight);
            _bestLinePaint!.Color = _theme.Color(0xBE6CCB5F, 0xB40F7B0F);
            canvas.DrawLine(plotLeft, bestY, plotRight, bestY, _bestLinePaint);
        }

        if (_cachedPathVersion != _dataVersion || Math.Abs(_cachedPathW - width) > 0.01f || Math.Abs(_cachedPathH - height) > 0.01f)
        {
            _cachedPathVersion = _dataVersion;
            _cachedPathW = width;
            _cachedPathH = height;
            using var lineBuilder = new SKPathBuilder();
            using var areaBuilder = new SKPathBuilder();
            for (int i = 0; i < _pointCount; i++)
            {
                float px = _pointCount == 1 ? plotLeft + (plotWidth * 0.5f) : plotLeft + (i * (plotWidth / (_pointCount - 1)));
                float py = plotBottom - ((float)(_accuracies[i] / 100.0) * plotHeight);
                _pointsX[i] = px;
                _pointsY[i] = py;
                if (i == 0)
                {
                    lineBuilder.MoveTo(px, py);
                    areaBuilder.MoveTo(px, plotBottom);
                }
                else
                {
                    lineBuilder.LineTo(px, py);
                }
                areaBuilder.LineTo(px, py);
                if (i == _pointCount - 1)
                {
                    areaBuilder.LineTo(px, plotBottom);
                    areaBuilder.Close();
                }
            }
            _linePath?.Dispose();
            _areaPath?.Dispose();
            _linePath = lineBuilder.Detach();
            _areaPath = areaBuilder.Detach();
        }

        SKColor accent = _theme.Color(0xFF60CDFF, 0xFF005FB8);
        if (_pointCount > 1)
        {
            p.FillAa.Color = SkiaRenderCache.WithAlpha(accent, _isDarkTheme ? (byte)44 : (byte)34);
            canvas.DrawPath(_areaPath!, p.FillAa);
            _linePaint!.Color = accent;
            canvas.DrawPath(_linePath!, _linePaint);
        }

        SKColor ptStroke = _theme.Color(0xFF242424, 0xFFFFFFFF);
        float radius = _pointCount > 40 ? 3f : 4.5f;
        for (int i = 0; i < _pointCount; i++)
        {
            p.FillAa.Color = ptStroke;
            canvas.DrawCircle(_pointsX[i], _pointsY[i], radius + 1.5f, p.FillAa);
            p.FillAa.Color = accent;
            canvas.DrawCircle(_pointsX[i], _pointsY[i], radius, p.FillAa);
        }

        float bottomLabelY = height - 8f;
        p.FillAa.Color = axisColor;
        if (_firstDateBlob.Blob is not null && plotWidth >= _firstDateBlob.Width)
        {
            float firstX = _pointCount == 1 ? Math.Clamp((plotLeft + plotWidth * 0.5f) - _firstDateBlob.MidX, plotLeft, plotRight - _firstDateBlob.Width) : plotLeft;
            canvas.DrawText(_firstDateBlob.Blob, firstX, bottomLabelY, p.FillAa);
        }

        if (_lastDateBlob.Blob is not null && plotWidth > _firstDateBlob.Width + _lastDateBlob.Width + 16f)
        {
            canvas.DrawText(_lastDateBlob.Blob, plotRight - _lastDateBlob.Width, bottomLabelY, p.FillAa);
        }
    }

    private void EnsureResources()
    {
        if (_resourcesReady)
        {
            return;
        }
        SKTypeface tf = FluentSkiaTypography.SharedUiTypeface;
        _axisFont = new SKFont(tf, 12f);
        _emptyFont = new SKFont(tf, 14f);
        _paints = new SkiaRenderCache.SkiaPaintBundle();
        _linePaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        _bestDashEffect = SKPathEffect.CreateDash([6f, 4f], 0f);
        _bestLinePaint = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, PathEffect = _bestDashEffect };
        _linePath = new SKPath();
        _areaPath = new SKPath();
        _yAxisBlobs = new SkiaRenderCache.CachedTextBlob[GridLabels.Length];
        for (int i = 0; i < GridLabels.Length; i++)
        {
            _yAxisBlobs[i] = SkiaRenderCache.CreateTextBlob(GridLabels[i], _axisFont);
        }
        _emptyBlob = SkiaRenderCache.CreateTextBlob("No graded practice runs recorded yet.", _emptyFont);
        _resourcesReady = true;
        RebuildDataBlobsIfReady();
    }

    private void RebuildDataBlobsIfReady()
    {
        if (!_resourcesReady || _axisFont is null)
        {
            return;
        }
        SkiaRenderCache.DisposeBlob(ref _firstDateBlob);
        SkiaRenderCache.DisposeBlob(ref _lastDateBlob);
        if (_firstDateLabel is not null)
        {
            _firstDateBlob = SkiaRenderCache.CreateTextBlob(_firstDateLabel, _axisFont);
        }
        if (_lastDateLabel is not null)
        {
            _lastDateBlob = SkiaRenderCache.CreateTextBlob(_lastDateLabel, _axisFont);
        }
    }

    private void DisposeResources()
    {
        lock (_drawSync)
        {
            _surfaceCache.Invalidate();
            _cachedPathVersion = -1;
            _cachedPathW = _cachedPathH = -1f;
            if (!_resourcesReady)
            {
                return;
            }
            _resourcesReady = false;
            SkiaRenderCache.DisposeBlobArray(_yAxisBlobs);
            _yAxisBlobs = [];
            SkiaRenderCache.DisposeBlob(ref _emptyBlob);
            SkiaRenderCache.DisposeBlob(ref _firstDateBlob);
            SkiaRenderCache.DisposeBlob(ref _lastDateBlob);
            SkiaRenderCache.DisposeAndNull(ref _linePath);
            SkiaRenderCache.DisposeAndNull(ref _areaPath);
            SkiaRenderCache.DisposeAndNull(ref _bestDashEffect);
            SkiaRenderCache.DisposeAndNull(ref _axisFont);
            SkiaRenderCache.DisposeAndNull(ref _emptyFont);
            SkiaRenderCache.DisposeAndNull(ref _paints);
            SkiaRenderCache.DisposeAndNull(ref _linePaint);
            SkiaRenderCache.DisposeAndNull(ref _bestLinePaint);
        }
    }
}
