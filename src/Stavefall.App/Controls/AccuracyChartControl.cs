using System.Globalization;
using SkiaSharp;
using Stavefall.App.Localization;
using Stavefall.Core.Models;

namespace Stavefall.App.Controls;

/// <summary>Pure Skia zero-per-frame-allocation line and area chart renderer displaying practice accuracy over time.</summary>
public sealed class AccuracyChartRenderer : SkiaRendererBase
{
    private static readonly float[] GridPercents = [0f, 25f, 50f, 75f, 100f];
    private static readonly string[] GridLabels = ["0%", "25%", "50%", "75%", "100%"];
    private const float BaseAxisFontSize = 12f;
    private const float MaxAxisFontSize = 18f;
    private const float BaseEmptyFontSize = 14f;
    private const float MaxEmptyFontSize = 24f;

    private readonly SkiaRenderCache.SkiaSurfaceCache _surfaceCache = new();
    private readonly SkiaRenderCache.SurfaceRecorder _recordChart;

    private double[] _accuracies = [];
    private float[] _pointsX = [], _pointsY = [];
    private int _pointCount, _dataVersion, _cachedPathVersion = -1;
    private float _cachedPathW = -1f, _cachedPathH = -1f;
    private double? _bestScore;
    private DateTime? _firstDateUtc, _lastDateUtc;
    private string? _firstDateLabel, _lastDateLabel;
    private float _maxYAxisBlobWidth;

    private SkiaRenderCache.SkiaPaintBundle? _paints;
    private SKFont? _axisFont, _emptyFont;
    private SKPaint? _linePaint, _bestLinePaint;
    private SKPathEffect? _bestDashEffect;
    private SKPath? _linePath, _areaPath;
    private SkiaRenderCache.CachedTextBlob[] _yAxisBlobs = [];
    private SkiaRenderCache.CachedTextBlob _emptyBlob, _firstDateBlob, _lastDateBlob;

    /// <summary>Initializes a new instance of <see cref="AccuracyChartRenderer"/>.</summary>
    public AccuracyChartRenderer(Action? onInvalidate = null) : base(onInvalidate) => _recordChart = RecordChartSurface;

    private protected override void OnThemeChangedLocked() => _surfaceCache.InvalidateImageOnly();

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
            _firstDateUtc = count > 0 ? chronologicalRuns[0].CompletedUtc : null;
            _lastDateUtc = count > 1 ? chronologicalRuns[count - 1].CompletedUtc : null;
            FormatDateLabelsLocked();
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

    internal override void ReleaseCaches() => ReleaseCachedImages();

    internal float AxisFontSizeForTest
    {
        get
        {
            lock (_drawSync)
            {
                EnsureResources();
                SyncTypographyAndLanguageLocked();
                return _axisFont?.Size ?? BaseAxisFontSize;
            }
        }
    }

    /// <inheritdoc />
    public override void Dispose()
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

    internal void DrawFrame(SKCanvas canvas, float width, float height)
    {
        if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 2f || height <= 2f)
        {
            return;
        }
        lock (_drawSync)
        {
            EnsureResources();
            SyncTypographyAndLanguageLocked();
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
        p.StrokeAa.Color = _theme.IsHighContrast ? _theme.HighContrastWindowText : _theme.Color(0xFF383838, 0xFFE2E5EB);
        p.StrokeAa.StrokeWidth = 1f;
        canvas.DrawRoundRect(new SKRect(0.5f, 0.5f, width - 0.5f, height - 0.5f), 4f, 4f, p.StrokeAa);

        float plotLeft = Math.Max(48f, MathF.Ceiling(_maxYAxisBlobWidth) + 14f);
        const float plotTop = 20f;
        float bottomReserve = Math.Max(26f, (_axisFont?.Size ?? BaseAxisFontSize) + 14f);
        float plotRight = Math.Max(plotLeft + 10f, width - 18f);
        float plotBottom = Math.Max(plotTop + 10f, height - bottomReserve);
        float plotWidth = plotRight - plotLeft;
        float plotHeight = plotBottom - plotTop;

        p.FillSharp.Color = _theme.Color(0xFF303030, 0xFFE8EBF0);
        SKColor axisColor = _theme.IsHighContrast ? _theme.HighContrastWindowText : _theme.Color(0xFFC5C5C5, 0xFF616161);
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
            _bestLinePaint!.Color = _theme.IsHighContrast ? _theme.HighContrastHotLight : _theme.Color(0xBE6CCB5F, 0xB40F7B0F);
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

        SKColor accent = _theme.IsHighContrast ? _theme.HighContrastHighlight : _theme.Color(0xFF60CDFF, 0xFF005FB8);
        if (_pointCount > 1)
        {
            if (!_theme.IsHighContrast)
            {
                p.FillAa.Color = SkiaRenderCache.WithAlpha(accent, _isDarkTheme ? (byte)44 : (byte)34);
                canvas.DrawPath(_areaPath!, p.FillAa);
            }
            _linePaint!.Color = accent;
            canvas.DrawPath(_linePath!, _linePaint);
        }

        SKColor ptStroke = _theme.IsHighContrast ? _theme.HighContrastWindow : _theme.Color(0xFF242424, 0xFFFFFFFF);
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
        ApplyUiScaleToFontsLocked();
        _paints = new SkiaRenderCache.SkiaPaintBundle();
        _linePaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        _bestDashEffect = SKPathEffect.CreateDash([6f, 4f], 0f);
        _bestLinePaint = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, PathEffect = _bestDashEffect };
        _linePath = new SKPath();
        _areaPath = new SKPath();
        RebuildYAxisBlobsLocked();
        _emptyBlob = SkiaRenderCache.CreateTextBlob(LocalizationService.Instance.CanvasNoPracticeRuns, _emptyFont);
        _resourcesReady = true;
        MarkTypographyAndLanguageSyncedLocked();
        RebuildDataBlobsIfReady();
    }

    private void SyncTypographyAndLanguageLocked()
    {
        if (!NeedsTypographyOrLanguageRefreshLocked(out bool uiScaleChanged, out bool cultureChanged))
        {
            return;
        }
        if (uiScaleChanged)
        {
            ApplyUiScaleToFontsLocked();
            RebuildYAxisBlobsLocked();
        }
        if (cultureChanged)
        {
            FormatDateLabelsLocked();
        }
        SkiaRenderCache.DisposeBlob(ref _emptyBlob);
        if (_emptyFont is not null)
        {
            _emptyBlob = SkiaRenderCache.CreateTextBlob(LocalizationService.Instance.CanvasNoPracticeRuns, _emptyFont);
        }
        RebuildDataBlobsIfReady();
        _dataVersion++;
        _surfaceCache.InvalidateImageOnly();
        MarkTypographyAndLanguageSyncedLocked();
    }

    private void ApplyUiScaleToFontsLocked()
    {
        if (_axisFont is not null)
        {
            _axisFont.Size = FluentSkiaTypography.ScaleFontSize(BaseAxisFontSize, MaxAxisFontSize);
        }
        if (_emptyFont is not null)
        {
            _emptyFont.Size = FluentSkiaTypography.ScaleFontSize(BaseEmptyFontSize, MaxEmptyFontSize);
        }
    }

    private void RebuildYAxisBlobsLocked()
    {
        SkiaRenderCache.DisposeBlobArray(_yAxisBlobs);
        _yAxisBlobs = new SkiaRenderCache.CachedTextBlob[GridLabels.Length];
        _maxYAxisBlobWidth = 0f;
        if (_axisFont is null)
        {
            return;
        }
        for (int i = 0; i < GridLabels.Length; i++)
        {
            _yAxisBlobs[i] = SkiaRenderCache.CreateTextBlob(GridLabels[i], _axisFont);
            if (_yAxisBlobs[i].Width > _maxYAxisBlobWidth)
            {
                _maxYAxisBlobWidth = _yAxisBlobs[i].Width;
            }
        }
    }

    private void FormatDateLabelsLocked()
    {
        CultureInfo culture = LocalizationService.Instance.CurrentCulture;
        string shortDate = culture.DateTimeFormat.ShortDatePattern;
        int dIdx = shortDate.IndexOf('d', StringComparison.Ordinal);
        int mIdx = shortDate.IndexOf('M', StringComparison.Ordinal);
        string dateFormat = dIdx >= 0 && mIdx >= 0 && dIdx < mIdx ? "dd/MM HH:mm" : "MM/dd HH:mm";
        _firstDateLabel = _firstDateUtc.HasValue ? _firstDateUtc.Value.ToLocalTime().ToString(dateFormat, culture) : null;
        _lastDateLabel = _lastDateUtc.HasValue ? _lastDateUtc.Value.ToLocalTime().ToString(dateFormat, culture) : null;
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
}
