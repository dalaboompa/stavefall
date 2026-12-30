using System.Globalization;
using System.Text;
using SkiaSharp;
using Stavefall.App.Localization;

namespace Stavefall.App.Controls;

/// <summary>Shared zero-allocation SkiaSharp helpers, surface/draw abstractions, note tables, and WCAG contrast ink selection.</summary>
internal static class SkiaRenderCache
{
    private static readonly float[] SrgbToLinearLut = CreateSrgbToLinearLut();

    public static readonly string[] PitchClassNames = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
    public static readonly string[] FlatPitchClassNames = ["C", "Db", "D", "Eb", "E", "F", "Gb", "G", "Ab", "A", "Bb", "B"];
    public static readonly bool[] IsBlackKeyTable = CreateBlackKeyTable();
    public static readonly string[] NoteNames = CreateNoteNames(wrongPrefix: false, flat: false);
    public static readonly string[] FlatNoteNames = CreateNoteNames(wrongPrefix: false, flat: true);
    public static readonly string[] WrongNoteLabels = CreateNoteNames(wrongPrefix: true, flat: false);
    public static readonly string[] WrongFlatNoteLabels = CreateNoteNames(wrongPrefix: true, flat: true);
    public static readonly string[] ReadyCountdownStrings = CreateReadyCountdownStrings();
    public static readonly string[] WaitStartKeyStrings = CreateWaitStartKeyStrings();

    internal const int MaxCachedCountdownSeconds = 10;

    internal delegate void SurfaceRecorder(SKCanvas canvas, float width, float height, int pxW, int pxH, float scaleX, float scaleY);

    internal struct CachedTextBlob
    {
        public SKTextBlob? Blob;
        public SKRect Bounds;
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

    public static SKColor WithAlpha(SKColor c, byte alpha) => new(c.Red, c.Green, c.Blue, alpha);

    public static bool TryAddRef(ref int refCount)
    {
        while (true)
        {
            int cur = Volatile.Read(ref refCount);
            if (cur <= 0)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref refCount, cur + 1, cur) == cur)
            {
                return true;
            }
        }
    }

    public static string GetHexColorLocked(Lock sync, ref SKColor field)
    {
        SKColor c;
        lock (sync)
        {
            c = field;
        }
        return $"#{c.Red:X2}{c.Green:X2}{c.Blue:X2}";
    }

    public static bool SetHexColorLocked(Lock sync, ref SKColor field, string value, Action? invalidate, Action? onChangedLocked = null)
    {
        if (!SKColor.TryParse(value, out SKColor parsed))
        {
            return false;
        }
        bool changed;
        lock (sync)
        {
            changed = parsed != field;
            if (changed)
            {
                field = parsed;
                onChangedLocked?.Invoke();
            }
        }
        if (changed)
        {
            invalidate?.Invoke();
        }
        return changed;
    }

    public static CachedTextBlob CreateTextBlob(string text, SKFont font, int stackallocLimit = 128)
    {
        if (string.IsNullOrEmpty(text))
        {
            return default;
        }

        string visualText = SkiaTextShaper.RequiresShapingOrBidi(text)
            ? SkiaTextShaper.PrepareForSkia(text)
            : text;

        if (AllGlyphsPresent(visualText, font))
        {
            SKTextBlob? blob = SKTextBlob.Create(visualText, font);
            if (blob is null)
            {
                return default;
            }
            int glyphCount = font.CountGlyphs(visualText);
            if (glyphCount <= 0)
            {
                SKRect fb = blob.Bounds;
                return new CachedTextBlob { Blob = blob, Bounds = fb, MidX = fb.MidX, MidY = fb.MidY, Width = fb.Width, AdvanceX = fb.Width };
            }

            Span<ushort> glyphs = glyphCount <= stackallocLimit ? stackalloc ushort[glyphCount] : new ushort[glyphCount];
            font.GetGlyphs(visualText, glyphs);
            float advance = font.MeasureText(glyphs, out SKRect tight);
            float width = tight.Width > 0f ? tight.Width : advance;
            SKRect bounds = tight.Width > 0f ? tight : blob.Bounds;
            return new CachedTextBlob { Blob = blob, Bounds = bounds, MidX = tight.MidX, MidY = tight.MidY, Width = width, AdvanceX = advance > 0f ? advance : width };
        }

        return CreateFallbackMultiRunBlob(visualText, font);
    }

    private static bool AllGlyphsPresent(string text, SKFont font)
    {
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (font.GetGlyph(rune.Value) == 0)
            {
                return false;
            }
        }
        return true;
    }

    private static CachedTextBlob CreateFallbackMultiRunBlob(string visualText, SKFont baseFont)
    {
        string? langTag = LocalizationService.Instance.CurrentCulture.Name;
        SKTypeface baseTypeface = baseFont.Typeface ?? FluentSkiaTypography.SharedUiTypeface;

        using var builder = new SKTextBlobBuilder();
        var runGlyphs = new List<ushort>(visualText.Length);
        SKTypeface? currentTypeface = null;
        float cursorX = 0f;
        SKRect unionTight = SKRect.Empty;
        bool hasTight = false;

        void FlushRun()
        {
            if (runGlyphs.Count == 0 || currentTypeface is null)
            {
                return;
            }

            bool isBase = ReferenceEquals(currentTypeface, baseTypeface);
            SKFont runFont = isBase ? baseFont : CloneFontWithTypeface(baseFont, currentTypeface);
            try
            {
                ushort[] glyphArray = runGlyphs.ToArray();
                SKRunBuffer runBuffer = builder.AllocateRun(runFont, glyphArray.Length, cursorX, 0f);
                runBuffer.SetGlyphs(glyphArray);

                float runAdvance = runFont.MeasureText(glyphArray, out SKRect runTight);
                if (runTight.Width > 0f || runTight.Height > 0f)
                {
                    var shifted = new SKRect(runTight.Left + cursorX, runTight.Top, runTight.Right + cursorX, runTight.Bottom);
                    unionTight = hasTight ? SKRect.Union(unionTight, shifted) : shifted;
                    hasTight = true;
                }
                cursorX += runAdvance > 0f ? runAdvance : runTight.Width;
            }
            finally
            {
                if (!isBase)
                {
                    runFont.Dispose();
                }
            }
            runGlyphs.Clear();
        }

        foreach (Rune rune in visualText.EnumerateRunes())
        {
            int cp = rune.Value;
            ushort g = baseFont.GetGlyph(cp);
            SKTypeface tf;
            if (g != 0)
            {
                tf = baseTypeface;
            }
            else
            {
                tf = FluentSkiaTypography.ResolveFallbackTypeface(cp, langTag);
                g = FluentSkiaTypography.GetGlyph(tf, cp);
            }

            if (currentTypeface is not null && !ReferenceEquals(tf, currentTypeface))
            {
                FlushRun();
            }
            currentTypeface = tf;
            runGlyphs.Add(g);
        }
        FlushRun();

        SKTextBlob? built = builder.Build();
        if (built is null)
        {
            return default;
        }
        SKRect bounds = hasTight ? unionTight : built.Bounds;
        float width = bounds.Width > 0f ? bounds.Width : cursorX;
        return new CachedTextBlob
        {
            Blob = built,
            Bounds = bounds,
            MidX = bounds.MidX,
            MidY = bounds.MidY,
            Width = width,
            AdvanceX = cursorX > 0f ? cursorX : width
        };
    }

    private static SKFont CloneFontWithTypeface(SKFont source, SKTypeface typeface) =>
        new(typeface, source.Size)
        {
            Edging = source.Edging,
            Subpixel = source.Subpixel,
            Embolden = source.Embolden,
            Hinting = source.Hinting,
            ScaleX = source.ScaleX,
            SkewX = source.SkewX
        };

    public static CachedTextBlob[] CreateDigitBlobs(SKFont font)
    {
        var digits = new CachedTextBlob[10];
        for (int d = 0; d < 10; d++)
        {
            digits[d] = CreateTextBlob(d.ToString(CultureInfo.InvariantCulture), font, 8);
        }
        return digits;
    }

    public static float MeasureIntDigitsWidth(int value, ReadOnlySpan<CachedTextBlob> digits)
    {
        if (digits.Length < 10)
        {
            return 0f;
        }
        uint n = value < 0 ? 0u : (uint)value;
        float w = 0f;
        do
        {
            w += digits[(int)(n % 10u)].AdvanceX;
            n /= 10u;
        } while (n > 0u);
        return w;
    }

    public static void DrawIntDigits(SKCanvas canvas, int value, float x, float y, ReadOnlySpan<CachedTextBlob> digits, SKPaint paint)
    {
        if (digits.Length < 10)
        {
            return;
        }
        uint n = value < 0 ? 0u : (uint)value;
        Span<int> buf = stackalloc int[10];
        int len = 0;
        do
        {
            buf[len++] = (int)(n % 10u);
            n /= 10u;
        } while (n > 0u);
        float cx = x;
        for (int i = len - 1; i >= 0; i--)
        {
            ref readonly CachedTextBlob b = ref digits[buf[i]];
            if (b.Blob is not null)
            {
                canvas.DrawText(b.Blob, cx, y, paint);
            }
            cx += b.AdvanceX;
        }
    }

    public static void DrawPill(SKCanvas canvas, SkiaPaintBundle paints, SKRect rect, float radius, SKColor bg, SKColor border, float strokeWidth = 1.25f)
    {
        paints.FillAa.Color = bg;
        canvas.DrawRoundRect(rect, radius, radius, paints.FillAa);
        paints.StrokeAa.Color = border;
        paints.StrokeAa.StrokeCap = SKStrokeCap.Butt;
        paints.StrokeAa.StrokeWidth = strokeWidth;
        canvas.DrawRoundRect(rect, radius, radius, paints.StrokeAa);
    }

    public static void DrawPillWithText(SKCanvas canvas, SkiaPaintBundle paints, SKRect rect, float radius, SKColor bg, SKColor border, SKColor fg, in CachedTextBlob blob, float strokeWidth = 1.25f)
    {
        DrawPill(canvas, paints, rect, radius, bg, border, strokeWidth);
        paints.FillAa.Color = fg;
        canvas.DrawText(blob.Blob, rect.MidX - blob.MidX, rect.MidY - blob.MidY, paints.FillAa);
    }

    public static void DrawCrossMark(SKCanvas canvas, SkiaPaintBundle paints, float cx, float cy, float half, SKColor color, float strokeWidth)
    {
        SKPaint stroke = paints.StrokeAa;
        stroke.Color = color;
        stroke.StrokeWidth = strokeWidth;
        stroke.StrokeCap = SKStrokeCap.Round;
        canvas.DrawLine(cx - half, cy - half, cx + half, cy + half, stroke);
        canvas.DrawLine(cx - half, cy + half, cx + half, cy - half, stroke);
        stroke.StrokeCap = SKStrokeCap.Butt;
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
        float rawY = m.SkewX == 0f ? MathF.Abs(m.ScaleY) : MathF.Sqrt(m.ScaleY * m.ScaleY + m.SkewX * m.SkewX);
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
            canvas.DrawImage(image, 0f, 0f, SKSamplingOptions.Default);
            canvas.Restore();
            return;
        }
        canvas.DrawImage(image, new SKRect(0f, 0f, logicalW * scaleX, logicalH * scaleY), new SKRect(destX, destY, destX + logicalW, destY + logicalH), SKSamplingOptions.Default);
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

    public static string FormatWrongNoteLabel(int pitch, bool flat = false)
    {
        int clamped = Math.Clamp(pitch, 0, 127);
        return LocalizationService.Format("Canvas_WrongNoteFormat", (flat ? FlatNoteNames : NoteNames)[clamped]);
    }

    public static string FormatReadyCountdown(int remainingSeconds)
    {
        int clamped = Math.Clamp(remainingSeconds, 0, MaxCachedCountdownSeconds);
        return LocalizationService.Format("Practice_ReadyCountdownFormat", clamped);
    }

    public static string FormatWaitStartKey(int pitch)
    {
        int clamped = Math.Clamp(pitch, 0, 127);
        return LocalizationService.Format("Practice_WaitingForKeyFormat", NoteNames[clamped]);
    }

    public static string FormatCountIn(int beatIndex, int totalBeats) =>
        totalBeats > 0
            ? LocalizationService.Format("Canvas_CountInFormat", beatIndex, totalBeats)
            : LocalizationService.Instance.CanvasCountIn;

    private static bool[] CreateBlackKeyTable()
    {
        var table = new bool[128];
        for (int p = 0; p < 128; p++)
        {
            table[p] = (p % 12) is 1 or 3 or 6 or 8 or 10;
        }
        return table;
    }

    private static string[] CreateNoteNames(bool wrongPrefix, bool flat)
    {
        string[] pitchClasses = flat ? FlatPitchClassNames : PitchClassNames;
        var names = new string[128];
        for (int p = 0; p < 128; p++)
        {
            string name = $"{pitchClasses[p % 12]}{(p / 12) - 1}";
            names[p] = wrongPrefix ? $"Wrong: {name}" : name;
        }
        return names;
    }

    private static string[] CreateReadyCountdownStrings()
    {
        var table = new string[MaxCachedCountdownSeconds + 1];
        for (int sec = 0; sec <= MaxCachedCountdownSeconds; sec++)
        {
            table[sec] = $"Starting in {sec}...";
        }
        return table;
    }

    private static string[] CreateWaitStartKeyStrings()
    {
        var table = new string[128];
        for (int p = 0; p < 128; p++)
        {
            table[p] = $"Press {NoteNames[p]} to start";
        }
        return table;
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
