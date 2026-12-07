using System.Globalization;
using System.Text.RegularExpressions;
using Stavefall.App.Controls;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>
/// Text drawn on the Skia canvases bypasses the XAML type ramp, so its sizes are checked here: labels use the
/// Fluent caption size (12 px) and nothing is smaller than Caption 2 (10 px), the smallest size in the ramp.
/// </summary>
public sealed partial class CanvasTextSizeTests
{
    private const float FluentCaption2 = 10f;

    [Fact]
    public void FallingNotesLabels_UseCaptionSize_WithCaption2Fallback()
    {
        Assert.Equal(12f, FallingNotesRenderer.LabelFontSize);
        Assert.Equal(FluentCaption2, FallingNotesRenderer.CompactLabelFontSize);
    }

    [Fact]
    public void EveryCanvasFont_IsAtLeastFluentCaption2()
    {
        string controls = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Controls");
        var tooSmall = new List<string>();
        int fontCount = 0;
        foreach (string file in Directory.EnumerateFiles(controls, "*.cs"))
        {
            foreach (Match m in LiteralFontSize().Matches(File.ReadAllText(file)))
            {
                fontCount++;
                float size = float.Parse(m.Groups["size"].Value, CultureInfo.InvariantCulture);
                if (size < FluentCaption2)
                {
                    tooSmall.Add($"{Path.GetFileName(file)}: new SKFont(..., {m.Groups["size"].Value}f)");
                }
            }
        }

        Assert.True(fontCount >= 5, $"Expected to find the canvas fonts, found {fontCount}.");
        Assert.True(tooSmall.Count == 0, "Canvas text below 10 px: " + string.Join("; ", tooSmall));
    }

    [GeneratedRegex(@"new SKFont\([^;()]*,\s*(?<size>\d+(?:\.\d+)?)f\)")]
    private static partial Regex LiteralFontSize();
}
