using System.Runtime.InteropServices;
using System.Xml.Linq;
using SkiaSharp;
using Stavefall.App.Controls;
using Xunit;

namespace Stavefall.E2E.Tests.Support;

internal static class HeadlessUiProbe
{
    public static int GetWhiteKeyIndexForPitch(int midiPitch)
    {
        int whiteIndex = 0;
        for (int p = FallingNotesRenderer.MinPianoPitch; p <= FallingNotesRenderer.MaxPianoPitch; p++)
        {
            int pc = p % 12;
            bool isBlack = pc is 1 or 3 or 6 or 8 or 10;
            if (p == midiPitch)
            {
                return isBlack ? -1 : whiteIndex;
            }

            if (!isBlack)
            {
                whiteIndex++;
            }
        }

        return -1;
    }

    public static SKRect GetWhiteKeyRect(FallingNotesRenderer renderer, float canvasWidth, float canvasHeight, int whiteKeyIndex)
    {
        float keyboardHeight = renderer.IsKeyboardOnly
            ? Math.Max(1f, canvasHeight)
            : Math.Clamp(canvasHeight * 0.22f, 88f, 140f);
        float hitLineY = renderer.IsKeyboardOnly
            ? 0f
            : Math.Max(40f, canvasHeight - keyboardHeight);
        float whiteW = canvasWidth / 52f;

        float topY = hitLineY + keyboardHeight * 0.68f;
        float rectHeight = Math.Max(4f, keyboardHeight * 0.28f);
        float x = whiteKeyIndex * whiteW + 1f;
        float rectWidth = Math.Max(2f, whiteW - 2f);
        return SKRect.Create(x, topY, rectWidth, rectHeight);
    }

    public static SKRect GetUpperFallingAreaRect(FallingNotesRenderer renderer, float canvasWidth, float canvasHeight)
    {
        float keyboardHeight = renderer.IsKeyboardOnly
            ? Math.Max(1f, canvasHeight)
            : Math.Clamp(canvasHeight * 0.22f, 88f, 140f);
        float hitLineY = renderer.IsKeyboardOnly
            ? 0f
            : Math.Max(40f, canvasHeight - keyboardHeight);

        return SKRect.Create(2f, 2f, Math.Max(4f, canvasWidth - 4f), Math.Max(4f, hitLineY - 6f));
    }

    public static SKBitmap CaptureRendererFrame(Action<SKCanvas, float, float> draw, int width, int height, double scale = 1.0)
    {
        return DpiRenderProbe.RenderAtDpi(draw, width, height, scale);
    }

    public static bool HasNonUniformPixels(SKBitmap bitmap, SKRect? region = null)
    {
        using SKPixmap pixmap = bitmap.PeekPixels();
        ReadOnlySpan<byte> bytes = pixmap.GetPixelSpan();
        int width = bitmap.Width;
        int height = bitmap.Height;
        int rowBytes = pixmap.RowBytes;

        int xStart = region is null ? 0 : Math.Clamp((int)Math.Ceiling(region.Value.Left), 0, width);
        int yStart = region is null ? 0 : Math.Clamp((int)Math.Ceiling(region.Value.Top), 0, height);
        int xEnd = region is null ? width : Math.Clamp((int)Math.Floor(region.Value.Right), 0, width);
        int yEnd = region is null ? height : Math.Clamp((int)Math.Floor(region.Value.Bottom), 0, height);

        if (xEnd <= xStart || yEnd <= yStart)
        {
            return false;
        }

        uint first = MemoryMarshal.Read<uint>(bytes.Slice(yStart * rowBytes + xStart * 4, 4));
        for (int y = yStart; y < yEnd; y++)
        {
            ReadOnlySpan<uint> rowU32 = MemoryMarshal.Cast<byte, uint>(bytes.Slice(y * rowBytes, width * 4));
            for (int x = xStart; x < xEnd; x++)
            {
                if (rowU32[x] != first)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static int CountDifferingPixels(SKBitmap a, SKBitmap b, SKRect? region = null)
    {
        using SKPixmap pixA = a.PeekPixels();
        using SKPixmap pixB = b.PeekPixels();
        ReadOnlySpan<byte> bytesA = pixA.GetPixelSpan();
        ReadOnlySpan<byte> bytesB = pixB.GetPixelSpan();

        int width = Math.Min(a.Width, b.Width);
        int height = Math.Min(a.Height, b.Height);

        int xStart = region is null ? 0 : Math.Clamp((int)Math.Ceiling(region.Value.Left), 0, width);
        int yStart = region is null ? 0 : Math.Clamp((int)Math.Ceiling(region.Value.Top), 0, height);
        int xEnd = region is null ? width : Math.Clamp((int)Math.Floor(region.Value.Right), 0, width);
        int yEnd = region is null ? height : Math.Clamp((int)Math.Floor(region.Value.Bottom), 0, height);

        if (xEnd <= xStart || yEnd <= yStart)
        {
            return 0;
        }

        int diff = 0;
        for (int y = yStart; y < yEnd; y++)
        {
            ReadOnlySpan<uint> rowA = MemoryMarshal.Cast<byte, uint>(bytesA.Slice(y * pixA.RowBytes, width * 4));
            ReadOnlySpan<uint> rowB = MemoryMarshal.Cast<byte, uint>(bytesB.Slice(y * pixB.RowBytes, width * 4));
            for (int x = xStart; x < xEnd; x++)
            {
                if (rowA[x] != rowB[x])
                {
                    diff++;
                }
            }
        }

        return diff;
    }

    public static XDocument LoadAppXaml(string relativePath)
    {
        string fullPath = Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", relativePath);
        Assert.True(File.Exists(fullPath), $"Missing WinUI XAML file '{fullPath}'.");
        return XDocument.Load(fullPath);
    }

    public static XElement? FindXamlElementByName(XDocument doc, string name)
    {
        return doc.Descendants().FirstOrDefault(e =>
            e.Attributes().Any(a => a.Name.LocalName == "Name" && string.Equals(a.Value, name, StringComparison.Ordinal)));
    }
}
