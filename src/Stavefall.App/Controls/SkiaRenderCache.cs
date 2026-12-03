using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace Stavefall.App.Controls;

/// <summary>Shared zero-allocation SkiaSharp helpers, surface/draw abstractions, note tables, and WCAG contrast ink selection.</summary>
internal static class SkiaRenderCache
{
    private static readonly float[] SrgbToLinearLut = CreateSrgbToLinearLut();

    public static readonly string[] PitchClassNames = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
    public static readonly bool[] IsBlackKeyTable = CreateBlackKeyTable();
    public static readonly string[] NoteNames = CreateNoteNames(wrongPrefix: false);
    public static readonly string[] WrongNoteLabels = CreateNoteNames(wrongPrefix: true);

    internal delegate void SurfaceRecorder(SKCanvas canvas, float width, float height, int pxW, int pxH, float scaleX, float scaleY);

    internal struct CachedTextBlob
    {
        public SKTextBlob? Blob;
        public float MidX, MidY, Width, AdvanceX;
    }

    internal sealed class SkiaPaintBundle : IDisposable
    {
        public readonly SKPaint FillSharp = new() { IsAntialias = false, Style = SKPaintStyle.Fill };
        public readonly SKPaint FillAa = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
        public readonly SKPaint StrokeSharp = new() { IsAntialias = false, Style = SKPaintStyle.Stroke };
        public readonly SKPaint StrokeAa = new() { IsAntialias = true, Style = SKPaintStyle.Stroke };

        public void Dispose()
        {
            FillSharp.Dispose();
            FillAa.Dispose();
            StrokeSharp.Dispose();
            StrokeAa.Dispose();
        }
    }

    internal sealed class SkiaDrawOperation(Action<SKCanvas, float, float> draw, Action<GRContext?>? onLease = null) : ICustomDrawOperation
    {
        private Rect _bounds;
        public Rect Bounds => _bounds;
        public void UpdateBounds(Rect bounds) => _bounds = bounds;
        public bool HitTest(Point p) => _bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose()
        {
        }

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature leaseFeature)
            {
                return;
            }
            using ISkiaSharpApiLease lease = leaseFeature.Lease();
            onLease?.Invoke(lease.GrContext);
            draw(lease.SkCanvas, (float)_bounds.Width, (float)_bounds.Height);
        }
    }

    internal sealed class SkiaSurfaceCache : IDisposable
    {
        private SKImage? _image;
        private int _version = -1;
        private object? _tag;
        private bool _flag;
        private float _w = -1f, _h = -1f, _sx = -1f, _sy = -1f, _seenW = -1f, _seenH = -1f, _seenSx = -1f, _seenSy = -1f;

        public void InvalidateImageOnly() => DisposeAndNull(ref _image);
        public void Dispose() => Invalidate();

        public void Invalidate()
        {
            DisposeAndNull(ref _image);
            _version = -1;
            _tag = null;
            _w = _h = _sx = _sy = _seenW = _seenH = _seenSx = _seenSy = -1f;
        }

        public bool TryDraw(SKCanvas canvas, float destX, float destY, float w, float h, bool flag, int version, object? tag, out float scaleX, out float scaleY, bool scaleCanvas, SurfaceRecorder record)
        {
            ExtractCanvasScale(canvas, out scaleX, out scaleY);
            bool isResize = _seenW > 0f && (Math.Abs(_seenW - w) >= 0.01f || Math.Abs(_seenH - h) >= 0.01f || Math.Abs(_seenSx - scaleX) >= 0.001f || Math.Abs(_seenSy - scaleY) >= 0.001f);
            _seenW = w;
            _seenH = h;
            _seenSx = scaleX;
            _seenSy = scaleY;

            bool valid = _image is not null && _version == version && _flag == flag && ReferenceEquals(_tag, tag)
                && Math.Abs(_w - w) < 0.01f && Math.Abs(_h - h) < 0.01f && Math.Abs(_sx - scaleX) < 0.001f && Math.Abs(_sy - scaleY) < 0.001f;

            if (!valid)
            {
                DisposeAndNull(ref _image);
                if (!isResize)
                {
                    _version = version;
                    _flag = flag;
                    _tag = tag;
                    _w = w;
                    _h = h;
                    _sx = scaleX;
                    _sy = scaleY;
                    int pxW = Math.Max(1, (int)MathF.Ceiling(w * scaleX)), pxH = Math.Max(1, (int)MathF.Ceiling(h * scaleY));
                    using SKSurface? surf = SKSurface.Create(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
                    if (surf is not null)
                    {
                        surf.Canvas.Clear(SKColors.Transparent);
                        if (scaleCanvas)
                        {
                            surf.Canvas.Scale(scaleX, scaleY);
                        }
                        record(surf.Canvas, w, h, pxW, pxH, scaleX, scaleY);
                        _image = surf.Snapshot();
                    }
                }
            }

            if (_image is not null)
            {
                DrawCachedImageAligned(canvas, _image, destX, destY, w, h, scaleX, scaleY);
                return true;
            }
            return false;
        }
    }

    public static SKColor ThemeColor(bool dark, uint darkArgb, uint lightArgb) => new(dark ? darkArgb : lightArgb);
    public static SKColor WithAlpha(SKColor c, byte alpha) => new(c.Red, c.Green, c.Blue, alpha);

    public static string GetHexColorLocked(Lock sync, ref SKColor field)
    {
        SKColor c;
        lock (sync)
        {
            c = field;
        }
        return $"#{c.Red:X2}{c.Green:X2}{c.Blue:X2}";
    }

    public static void SetHexColorLocked(Lock sync, ref SKColor field, string value, Control owner)
    {
        if (!SKColor.TryParse(value, out SKColor parsed))
        {
            return;
        }
        bool changed;
        lock (sync)
        {
            changed = parsed != field;
            if (changed)
            {
                field = parsed;
            }
        }
        if (changed)
        {
            owner.InvalidateVisual();
        }
    }

    public static CachedTextBlob CreateTextBlob(string text, SKFont font, int stackallocLimit = 128)
    {
        SKTextBlob? blob = SKTextBlob.Create(text, font);
        if (blob is null)
        {
            return default;
        }
        int glyphCount = font.CountGlyphs(text);
        if (glyphCount <= 0)
        {
            SKRect fb = blob.Bounds;
            return new CachedTextBlob { Blob = blob, MidX = fb.MidX, MidY = fb.MidY, Width = fb.Width, AdvanceX = fb.Width };
        }

        Span<ushort> glyphs = glyphCount <= stackallocLimit ? stackalloc ushort[glyphCount] : new ushort[glyphCount];
        font.GetGlyphs(text, glyphs);
        float advance = font.MeasureText(glyphs, out SKRect tight);
        float width = tight.Width > 0f ? tight.Width : advance;
        return new CachedTextBlob { Blob = blob, MidX = tight.MidX, MidY = tight.MidY, Width = width, AdvanceX = advance > 0f ? advance : width };
    }

    public static void DisposeBlob(ref CachedTextBlob entry)
    {
        entry.Blob?.Dispose();
        entry = default;
    }

    public static void DisposeBlobArray(CachedTextBlob[]? entries, bool clearInPlace = false)
    {
        if (entries is null)
        {
            return;
        }
        for (int i = 0; i < entries.Length; i++)
        {
            entries[i].Blob?.Dispose();
            if (clearInPlace)
            {
                entries[i] = default;
            }
        }
    }

    public static void DisposePictureArray(SKPicture?[]? pictures, bool clearInPlace = false)
    {
        if (pictures is null)
        {
            return;
        }
        for (int i = 0; i < pictures.Length; i++)
        {
            pictures[i]?.Dispose();
            if (clearInPlace)
            {
                pictures[i] = null;
            }
        }
    }

    public static void DisposeAndNull<T>(ref T? resource) where T : class, IDisposable
    {
        if (resource is not null)
        {
            resource.Dispose();
            resource = null;
        }
    }

    public static void ExtractCanvasScale(SKCanvas canvas, out float scaleX, out float scaleY)
    {
        SKMatrix m = canvas.TotalMatrix;
        float rawX = m.SkewY == 0f ? MathF.Abs(m.ScaleX) : MathF.Sqrt(m.ScaleX * m.ScaleX + m.SkewY * m.SkewY);
        float rawY = m.SkewX == 0f ? MathF.Abs(m.ScaleY) : MathF.Sqrt(m.SkewX * m.SkewX + m.ScaleY * m.ScaleY);
        scaleX = Math.Clamp(MathF.Round(rawX * 100f) / 100f, 1f, 4f);
        scaleY = Math.Clamp(MathF.Round(rawY * 100f) / 100f, 1f, 4f);
    }

    public static int ComputeSnappedStrokePx(float scale, float logicalStroke = 1f) => Math.Max(1, (int)MathF.Round(logicalStroke * scale));

    public static void DrawCachedImageAligned(SKCanvas canvas, SKImage image, float destX, float destY, float logicalW, float logicalH, float scaleX, float scaleY)
    {
        SKMatrix m = canvas.TotalMatrix;
        if (m.SkewX == 0f && m.SkewY == 0f)
        {
            canvas.Save();
            canvas.ResetMatrix();
            canvas.Translate(MathF.Round(m.TransX + destX * m.ScaleX), MathF.Round(m.TransY + destY * m.ScaleY));
            canvas.DrawImage(image, 0f, 0f);
            canvas.Restore();
            return;
        }

        canvas.DrawImage(image, new SKRect(0f, 0f, logicalW * scaleX, logicalH * scaleY), new SKRect(destX, destY, destX + logicalW, destY + logicalH));
    }

    public static void DrawSnappedVerticalBar(SKCanvas canvas, float logicalX, float logicalTop, float logicalBottom, int strokePx, SKPaint fillPaint)
    {
        SKMatrix m = canvas.TotalMatrix;
        if (m.SkewX == 0f && m.SkewY == 0f)
        {
            float devTop = MathF.Round(m.TransY + logicalTop * m.ScaleY), devBot = MathF.Round(m.TransY + logicalBottom * m.ScaleY);
            if (devBot > devTop)
            {
                canvas.Save();
                canvas.ResetMatrix();
                canvas.DrawRect(MathF.Round(m.TransX + logicalX * m.ScaleX) - (strokePx >> 1), devTop, strokePx, devBot - devTop, fillPaint);
                canvas.Restore();
            }

            return;
        }

        canvas.DrawRect(logicalX, logicalTop, strokePx / Math.Max(1f, MathF.Abs(m.ScaleX)), logicalBottom - logicalTop, fillPaint);
    }

    public static void DrawSnappedHorizontalBar(SKCanvas canvas, float logicalLeft, float logicalRight, float logicalY, int strokePx, SKPaint fillPaint)
    {
        SKMatrix m = canvas.TotalMatrix;
        if (m.SkewX == 0f && m.SkewY == 0f)
        {
            float devLeft = MathF.Round(m.TransX + logicalLeft * m.ScaleX), devRight = MathF.Round(m.TransX + logicalRight * m.ScaleX);
            if (devRight > devLeft)
            {
                canvas.Save();
                canvas.ResetMatrix();
                canvas.DrawRect(devLeft, MathF.Round(m.TransY + logicalY * m.ScaleY) - (strokePx >> 1), devRight - devLeft, strokePx, fillPaint);
                canvas.Restore();
            }

            return;
        }

        canvas.DrawRect(logicalLeft, logicalY, logicalRight - logicalLeft, strokePx / Math.Max(1f, MathF.Abs(m.ScaleY)), fillPaint);
    }

    public static SKColor AlphaBlendOver(SKColor fg, SKColor bg)
    {
        if (fg.Alpha >= 255)
        {
            return fg;
        }
        float a = fg.Alpha / 255f, invA = 1f - a;
        return new SKColor(
            (byte)Math.Clamp((int)MathF.Round(fg.Red * a + bg.Red * invA), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(fg.Green * a + bg.Green * invA), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(fg.Blue * a + bg.Blue * invA), 0, 255),
            255);
    }

    public static SKColor SelectContrastingInk(SKColor fill, SKColor underlay, byte inkAlpha = 255)
    {
        SKColor c = AlphaBlendOver(fill, underlay);
        float lum = (0.2126f * SrgbToLinearLut[c.Red]) + (0.7152f * SrgbToLinearLut[c.Green]) + (0.0722f * SrgbToLinearLut[c.Blue]);
        return lum > 0.17912878f ? new SKColor(0x00, 0x00, 0x00, inkAlpha) : new SKColor(0xFF, 0xFF, 0xFF, inkAlpha);
    }

    private static bool[] CreateBlackKeyTable()
    {
        var table = new bool[128];
        for (int p = 0; p < 128; p++)
        {
            table[p] = (p % 12) is 1 or 3 or 6 or 8 or 10;
        }
        return table;
    }

    private static string[] CreateNoteNames(bool wrongPrefix)
    {
        var names = new string[128];
        for (int p = 0; p < 128; p++)
        {
            string name = $"{PitchClassNames[p % 12]}{(p / 12) - 1}";
            names[p] = wrongPrefix ? $"Wrong: {name}" : name;
        }

        return names;
    }

    private static float[] CreateSrgbToLinearLut()
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            float s = i / 255f;
            lut[i] = s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }
        return lut;
    }
}
