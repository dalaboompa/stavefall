using System.Runtime.InteropServices;
using SkiaSharp;

namespace Stavefall.E2E.Tests.Support;

internal readonly record struct ResolutionProfile(string Name, int Width, int Height, string AspectTag);

internal readonly record struct SnapWidthProfile(string Name, int Width, int Height, string SourceProfile);

internal readonly record struct DpiSharpnessMetrics(
    int TotalPixels,
    int CrispWhitePixels,
    int DarkDividerPixels,
    int IntermediateGrayPixels,
    double IntermediateGrayRatio,
    bool HasNonUniformPixels);

internal static class DpiRenderProbe
{
    public static readonly IReadOnlyList<ResolutionProfile> ResolutionProfiles =
    [
        new("1024x640", 1024, 640, "16:10"),
        new("1280x640", 1280, 640, "2:1"),
        new("1280x672", 1280, 672, "16:9-WorkArea"),
        new("1280x720", 1280, 720, "16:9"),
        new("1366x688", 1366, 688, "16:9-WorkArea"),
        new("1366x768", 1366, 768, "16:9"),
        new("1600x900", 1600, 900, "16:9"),
        new("1920x1080", 1920, 1080, "16:9"),
        new("2560x1440", 2560, 1440, "16:9"),
        new("3840x2160", 3840, 2160, "16:9"),
        new("1280x800", 1280, 800, "16:10"),
        new("1440x900", 1440, 900, "16:10"),
        new("1512x982", 1512, 982, "16:10"),
        new("1680x1050", 1680, 1050, "16:10"),
        new("1248x832", 1248, 832, "3:2"),
        new("1368x912", 1368, 912, "3:2"),
        new("1440x960", 1440, 960, "3:2"),
        new("1504x1003", 1504, 1003, "3:2"),
        new("1536x960", 1536, 960, "16:10"),
        new("1920x1200", 1920, 1200, "16:10")
    ];

    public static readonly IReadOnlyList<int> Snap5050Widths = [640, 683, 752, 960];

    public static readonly IReadOnlyList<SnapWidthProfile> Snap5050Profiles =
    [
        new("Snap50-640x720", 640, 720, "1280x720"),
        new("Snap50-683x768", 683, 768, "1366x768"),
        new("Snap50-752x982", 752, 982, "1504x1003"),
        new("Snap50-960x1080", 960, 1080, "1920x1080")
    ];

    public static readonly IReadOnlyList<double> DpiScales = [1.0, 1.25, 1.5, 2.0, 2.5];

    public static SKBitmap RenderAtDpi(
        Action<SKCanvas, float, float> draw,
        double logicalWidth,
        double logicalHeight,
        double scale)
    {
        ArgumentNullException.ThrowIfNull(draw);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(logicalWidth, 0.0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(logicalHeight, 0.0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(scale, 0.0);

        int pxW = Math.Max(1, (int)Math.Ceiling(logicalWidth * scale));
        int pxH = Math.Max(1, (int)Math.Ceiling(logicalHeight * scale));

        using SKSurface surface = SKSurface.Create(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException($"Failed to create SKSurface of size {pxW}x{pxH}.");

        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Save();
        surface.Canvas.Scale((float)scale, (float)scale);
        draw(surface.Canvas, (float)logicalWidth, (float)logicalHeight);
        surface.Canvas.Restore();
        surface.Canvas.Flush();

        var bitmap = new SKBitmap(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using SKImage snapshot = surface.Snapshot();
        using SKPixmap pixmap = snapshot.PeekPixels();
        pixmap.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0);
        return bitmap;
    }

    public static DpiSharpnessMetrics AnalyzeSharpness(SKBitmap bitmap, SKRectI? region = null)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        int width = bitmap.Width;
        int height = bitmap.Height;
        int xStart = region is null ? 0 : Math.Clamp(region.Value.Left, 0, width);
        int yStart = region is null ? 0 : Math.Clamp(region.Value.Top, 0, height);
        int xEnd = region is null ? width : Math.Clamp(region.Value.Right, 0, width);
        int yEnd = region is null ? height : Math.Clamp(region.Value.Bottom, 0, height);

        if (xEnd <= xStart || yEnd <= yStart)
        {
            return new DpiSharpnessMetrics(0, 0, 0, 0, 0.0, false);
        }

        using SKPixmap pixmap = bitmap.PeekPixels();
        ReadOnlySpan<byte> bytes = pixmap.GetPixelSpan();
        int rowBytes = pixmap.RowBytes;

        int totalPixels = 0;
        int nonTransparentPixels = 0;
        int crispWhite = 0;
        int darkDivider = 0;
        int intermediateGray = 0;
        bool hasNonUniform = false;
        uint? firstPixel = null;

        for (int y = yStart; y < yEnd; y++)
        {
            ReadOnlySpan<byte> row = bytes.Slice(y * rowBytes, width * 4);
            ReadOnlySpan<uint> rowU32 = MemoryMarshal.Cast<byte, uint>(row);
            for (int x = xStart; x < xEnd; x++)
            {
                uint px = rowU32[x];
                if (!firstPixel.HasValue)
                {
                    firstPixel = px;
                }
                else if (px != firstPixel.Value)
                {
                    hasNonUniform = true;
                }

                totalPixels++;

                int offset = x * 4;
                if (row[offset + 3] == 0)
                {
                    continue;
                }

                nonTransparentPixels++;
                int b = row[offset];
                int g = row[offset + 1];
                int r = row[offset + 2];
                int lum = (r + g + b) / 3;

                if (lum >= 250)
                {
                    crispWhite++;
                }
                else if (lum <= 205)
                {
                    darkDivider++;
                }
                else
                {
                    intermediateGray++;
                }
            }
        }

        double intermediateRatio = nonTransparentPixels > 0 ? (double)intermediateGray / nonTransparentPixels : 0.0;
        return new DpiSharpnessMetrics(
            TotalPixels: totalPixels,
            CrispWhitePixels: crispWhite,
            DarkDividerPixels: darkDivider,
            IntermediateGrayPixels: intermediateGray,
            IntermediateGrayRatio: intermediateRatio,
            HasNonUniformPixels: hasNonUniform);
    }
}
