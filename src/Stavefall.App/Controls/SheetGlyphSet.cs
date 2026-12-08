using SkiaSharp;
using Stavefall.Core.Notation;

namespace Stavefall.App.Controls;

/// <summary>Reference-counted immutable SMuFL and bar-number glyph/font set shared between UI and background chunk workers.</summary>
internal sealed class SheetGlyphSet : IDisposable
{
    private int _refCount = 1;

    public readonly float StaffSpace;
    public readonly SKFont SmuflFont, BarNumFont;
    public readonly SKRect BraceBounds;
    public SkiaRenderCache.CachedTextBlob Brace, GClef, FClef, WholeHead, HalfHead, BlackHead, Dot, Flat, Natural, Sharp;
    public readonly SkiaRenderCache.CachedTextBlob[] TimeSigDigits = new SkiaRenderCache.CachedTextBlob[10];
    public readonly SkiaRenderCache.CachedTextBlob[] Flags = new SkiaRenderCache.CachedTextBlob[6];
    public readonly SkiaRenderCache.CachedTextBlob[] Rests = new SkiaRenderCache.CachedTextBlob[6];

    public SheetGlyphSet(float staffSpace)
    {
        StaffSpace = staffSpace;
        SmuflFont = new SKFont(FluentSkiaTypography.SharedBravuraTypeface, staffSpace * 4f);
        BarNumFont = new SKFont(FluentSkiaTypography.SharedUiTypeface, 12f);
        Brace = SkiaRenderCache.CreateTextBlob("\uE000", SmuflFont, 16);
        BraceBounds = Brace.Bounds;
        GClef = SkiaRenderCache.CreateTextBlob("\uE050", SmuflFont, 16);
        FClef = SkiaRenderCache.CreateTextBlob("\uE062", SmuflFont, 16);
        WholeHead = SkiaRenderCache.CreateTextBlob("\uE0A2", SmuflFont, 16);
        HalfHead = SkiaRenderCache.CreateTextBlob("\uE0A3", SmuflFont, 16);
        BlackHead = SkiaRenderCache.CreateTextBlob("\uE0A4", SmuflFont, 16);
        Dot = SkiaRenderCache.CreateTextBlob("\uE1E7", SmuflFont, 16);
        Flat = SkiaRenderCache.CreateTextBlob("\uE260", SmuflFont, 16);
        Natural = SkiaRenderCache.CreateTextBlob("\uE261", SmuflFont, 16);
        Sharp = SkiaRenderCache.CreateTextBlob("\uE262", SmuflFont, 16);
        for (int d = 0; d < 10; d++)
        {
            TimeSigDigits[d] = SkiaRenderCache.CreateTextBlob(char.ConvertFromUtf32(0xE080 + d), SmuflFont, 16);
        }
        for (int f = 0; f < 6; f++)
        {
            Flags[f] = SkiaRenderCache.CreateTextBlob(char.ConvertFromUtf32(0xE240 + f), SmuflFont, 16);
            Rests[f] = SkiaRenderCache.CreateTextBlob(char.ConvertFromUtf32(0xE4E3 + f), SmuflFont, 16);
        }
    }

    public SkiaRenderCache.CachedTextBlob GetNoteheadBlob(NoteDurationKind kind)
        => kind == NoteDurationKind.Whole ? WholeHead : kind == NoteDurationKind.Half ? HalfHead : BlackHead;

    public bool TryAddRef()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _refCount);
            if (cur <= 0)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref _refCount, cur + 1, cur) == cur)
            {
                return true;
            }
        }
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _refCount) != 0)
        {
            return;
        }
        SkiaRenderCache.DisposeBlob(ref Brace);
        SkiaRenderCache.DisposeBlob(ref GClef);
        SkiaRenderCache.DisposeBlob(ref FClef);
        SkiaRenderCache.DisposeBlob(ref WholeHead);
        SkiaRenderCache.DisposeBlob(ref HalfHead);
        SkiaRenderCache.DisposeBlob(ref BlackHead);
        SkiaRenderCache.DisposeBlob(ref Dot);
        SkiaRenderCache.DisposeBlob(ref Flat);
        SkiaRenderCache.DisposeBlob(ref Natural);
        SkiaRenderCache.DisposeBlob(ref Sharp);
        SkiaRenderCache.DisposeBlobArray(TimeSigDigits, clearInPlace: true);
        SkiaRenderCache.DisposeBlobArray(Flags, clearInPlace: true);
        SkiaRenderCache.DisposeBlobArray(Rests, clearInPlace: true);
        SmuflFont.Dispose();
        BarNumFont.Dispose();
    }

    public void Dispose() => Release();
}
