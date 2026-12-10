using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SkiaSharp;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

/// <summary>
/// CI-safe Tier 1 verification of redesigned application icons, MSIX manifest images,
/// Microsoft Store promotional artwork, and workspace asset path resolution.
/// Independent of git-ignored <c>artifacts/</c>.
/// </summary>
[Trait("Category", "Branding")]
public sealed partial class BrandingAssetsTests
{
    private static readonly int[] RequiredIcoSizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
    private static readonly int[] Scales = [100, 125, 150, 200, 400];
    private static readonly int[] TargetSizes = [16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256];
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly SKColor LightShellBg = new(243, 243, 243); // #F3F3F3
    private static readonly SKColor DarkShellBg = new(28, 28, 28);     // #1C1C1C

    [Fact]
    public void AppIconIco_HasAllNinePngFrames_WithValidTransparencyCoverageAndContrast()
    {
        string icoPath = Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Assets", "stavefall.ico");
        Assert.True(File.Exists(icoPath), $"Missing app icon file '{icoPath}'.");

        byte[] raw = File.ReadAllBytes(icoPath);
        Assert.True(raw.Length >= 6, "stavefall.ico is too small for ICONDIR header.");

        using var ms = new MemoryStream(raw, writable: false);
        using var reader = new BinaryReader(ms);

        ushort reserved = reader.ReadUInt16();
        ushort type = reader.ReadUInt16();
        ushort count = reader.ReadUInt16();

        Assert.Equal((ushort)0, reserved);
        Assert.Equal((ushort)1, type);
        Assert.Equal((ushort)RequiredIcoSizes.Length, count);

        int headerEnd = 6 + (count * 16);
        Assert.True(raw.Length >= headerEnd, "stavefall.ico is truncated inside ICONDIRENTRY directory.");

        var entries = new List<(int Size, uint BytesInRes, uint Offset)>(count);
        for (int i = 0; i < count; i++)
        {
            byte bWidth = reader.ReadByte();
            byte bHeight = reader.ReadByte();
            _ = reader.ReadByte(); // bColorCount
            _ = reader.ReadByte(); // bReserved
            _ = reader.ReadUInt16(); // wPlanes
            _ = reader.ReadUInt16(); // wBitCount
            uint bytesInRes = reader.ReadUInt32();
            uint imageOffset = reader.ReadUInt32();

            int width = bWidth == 0 ? 256 : bWidth;
            int height = bHeight == 0 ? 256 : bHeight;
            Assert.Equal(width, height);
            Assert.True(bytesInRes > 0, $"stavefall.ico frame {width}px has zero byte length.");
            Assert.True(
                imageOffset >= (uint)headerEnd && (ulong)imageOffset + bytesInRes <= (ulong)raw.Length,
                $"stavefall.ico frame {width}px has out-of-bounds offset/size ({imageOffset}/{bytesInRes}).");

            entries.Add((width, bytesInRes, imageOffset));
        }

        int[] actualSizes = [.. entries.Select(e => e.Size).Order()];
        Assert.Equal(RequiredIcoSizes, actualSizes);

        foreach ((int size, uint bytesInRes, uint offset) in entries)
        {
            ReadOnlySpan<byte> payload = raw.AsSpan((int)offset, (int)bytesInRes);
            Assert.True(
                payload.Length >= PngSignature.Length && payload[..PngSignature.Length].SequenceEqual(PngSignature),
                $"stavefall.ico frame {size}px is expected to be PNG-compressed.");

            using SKBitmap frame = SKBitmap.Decode(payload);
            Assert.NotNull(frame);
            Assert.Equal(size, frame.Width);
            Assert.Equal(size, frame.Height);
            AssertNonUniformPixels(frame, $"stavefall.ico[{size}px]");
            AssertOuterCornersTransparent(frame, $"stavefall.ico[{size}px]");
            AssertSubjectCoverageInRange(frame, 0.15, 0.85, $"stavefall.ico[{size}px]");

            if (size is 24 or 256)
            {
                AssertContrastPasses(frame, LightShellBg, "#F3F3F3", $"stavefall.ico[{size}px]");
                AssertContrastPasses(frame, DarkShellBg, "#1C1C1C", $"stavefall.ico[{size}px]");
            }
        }
    }

    [Fact]
    public void AppIcon256AndAll78MsixImages_DecodeCleanlyWithExactDimensionsAlphaPaddingAndContrast()
    {
        string appPngPath = Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Assets", "stavefall-256.png");
        Assert.True(File.Exists(appPngPath), $"Missing '{appPngPath}'.");
        using (SKBitmap app256 = DecodePng(appPngPath, 256, 256))
        {
            AssertNonUniformPixels(app256, "stavefall-256.png");
            AssertOuterCornersTransparent(app256, "stavefall-256.png");
            AssertSubjectCoverageInRange(app256, 0.15, 0.85, "stavefall-256.png");
            AssertOpticalMargin(app256, 12, 244, "stavefall-256.png");
            AssertContrastPasses(app256, LightShellBg, "#F3F3F3", "stavefall-256.png");
            AssertContrastPasses(app256, DarkShellBg, "#1C1C1C", "stavefall-256.png");
        }

        string imagesDir = Path.Combine(E2ERepoPaths.RepoRoot, "packaging", "msix", "Images");
        Assert.True(Directory.Exists(imagesDir), $"Missing MSIX Images directory '{imagesDir}'.");

        var expectedNames = new HashSet<string>(StringComparer.Ordinal);

        (string Name, int BaseW, int BaseH, bool IsOpaque)[] scaleSpecs =
        [
            ("Square44x44Logo", 44, 44, false),
            ("Square71x71Logo", 71, 71, false),
            ("Square150x150Logo", 150, 150, false),
            ("Square310x310Logo", 310, 310, false),
            ("Wide310x150Logo", 310, 150, true),
            ("StoreLogo", 50, 50, false),
            ("SplashScreen", 620, 300, true)
        ];

        foreach ((string baseName, int baseW, int baseH, bool isOpaque) in scaleSpecs)
        {
            foreach (int scale in Scales)
            {
                double factor = scale / 100.0;
                int expectedW = (int)((baseW * factor) + 0.5);
                int expectedH = (int)((baseH * factor) + 0.5);
                string fileName = $"{baseName}.scale-{scale}.png";
                expectedNames.Add(fileName);

                string fullPath = Path.Combine(imagesDir, fileName);
                using SKBitmap bmp = DecodePng(fullPath, expectedW, expectedH);
                AssertNonUniformPixels(bmp, fileName);

                if (isOpaque)
                {
                    AssertFullyOpaque(bmp, fileName);
                    if (string.Equals(baseName, "SplashScreen", StringComparison.Ordinal))
                    {
                        AssertSplashScreenOuterBackground(bmp, new SKColor(0x0B, 0x14, 0x26), fileName);
                    }
                }
                else
                {
                    AssertOuterCornersTransparent(bmp, fileName);
                    AssertSubjectCoverageInRange(bmp, 0.15, 0.85, fileName);
                }
            }
        }

        SKBitmap? darkUnplated256 = null;
        SKBitmap? lightUnplated256 = null;
        try
        {
            foreach (int size in TargetSizes)
            {
                foreach (string suffix in new[] { string.Empty, "_altform-unplated", "_altform-lightunplated" })
                {
                    string fileName = $"Square44x44Logo.targetsize-{size}{suffix}.png";
                    expectedNames.Add(fileName);

                    string fullPath = Path.Combine(imagesDir, fileName);
                    SKBitmap bmp = DecodePng(fullPath, size, size);
                    try
                    {
                        AssertNonUniformPixels(bmp, fileName);
                        AssertOuterCornersTransparent(bmp, fileName);
                        AssertSubjectCoverageInRange(bmp, 0.15, 0.85, fileName);

                        if (size == 256 && string.Equals(suffix, "_altform-unplated", StringComparison.Ordinal))
                        {
                            AssertOpticalMargin(bmp, 12, 244, fileName);
                            AssertContrastPasses(bmp, DarkShellBg, "#1C1C1C", fileName);
                            darkUnplated256 = bmp;
                            bmp = null!;
                        }
                        else if (size == 256 && string.Equals(suffix, "_altform-lightunplated", StringComparison.Ordinal))
                        {
                            AssertOpticalMargin(bmp, 12, 244, fileName);
                            AssertContrastPasses(bmp, LightShellBg, "#F3F3F3", fileName);
                            lightUnplated256 = bmp;
                            bmp = null!;
                        }
                    }
                    finally
                    {
                        bmp?.Dispose();
                    }
                }
            }

            Assert.NotNull(darkUnplated256);
            Assert.NotNull(lightUnplated256);
            double meanDiff = ComputeMeanAbsoluteChannelDifference(darkUnplated256!, lightUnplated256!);
            Assert.True(
                meanDiff > 0.5,
                $"Expected _altform-lightunplated.png (256px) to differ measurably from _altform-unplated.png (meanDiff={meanDiff:F4}).");
        }
        finally
        {
            darkUnplated256?.Dispose();
            lightUnplated256?.Dispose();
        }

        const string storeListingName = "StoreListing.AppTileIcon.300.png";
        expectedNames.Add(storeListingName);
        string storeListingPath = Path.Combine(imagesDir, storeListingName);
        using (SKBitmap listingBmp = DecodePng(storeListingPath, 300, 300))
        {
            AssertNonUniformPixels(listingBmp, storeListingName);
            AssertOuterCornersTransparent(listingBmp, storeListingName);
            AssertSubjectCoverageInRange(listingBmp, 0.15, 0.85, storeListingName);
        }

        string storeTilePath = Path.Combine(E2ERepoPaths.RepoRoot, "branding", "store", "StoreTileIcon_300x300.png");
        if (File.Exists(storeTilePath))
        {
            Assert.Equal(File.ReadAllBytes(storeTilePath), File.ReadAllBytes(storeListingPath));
        }

        Assert.Equal(78, expectedNames.Count);
        string[] actualFiles = [.. Directory.GetFiles(imagesDir).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)];
        string[] expectedSorted = [.. expectedNames.Order(StringComparer.Ordinal)];
        Assert.Equal(expectedSorted, actualFiles);
    }

    [Fact]
    public void StorePromotionalAssets_AllSixDecodeCleanlyWithExactDimensionsAndOpacityRules()
    {
        string storeDir = Path.Combine(E2ERepoPaths.RepoRoot, "branding", "store");
        Assert.True(Directory.Exists(storeDir), $"Missing Store assets directory '{storeDir}'.");

        (string FileName, int Width, int Height, bool StrictlyOpaque)[] specs =
        [
            ("StoreTileIcon_300x300.png", 300, 300, false),
            ("BoxArt_2160x2160.png", 2160, 2160, true),
            ("PosterArt_1440x2160.png", 1440, 2160, true),
            ("SuperHeroArt_3840x2160.png", 3840, 2160, true),
            ("TitledHeroArt_1920x1080.png", 1920, 1080, true),
            ("PromoSquare_1080x1080.png", 1080, 1080, true)
        ];

        foreach ((string fileName, int width, int height, bool strictlyOpaque) in specs)
        {
            string fullPath = Path.Combine(storeDir, fileName);
            using SKBitmap bmp = DecodePng(fullPath, width, height);
            AssertNonUniformPixels(bmp, fileName);

            if (strictlyOpaque)
            {
                AssertFullyOpaque(bmp, fileName);
            }
            else
            {
                AssertOuterCornersTransparent(bmp, fileName);
                AssertSubjectCoverageInRange(bmp, 0.15, 0.85, fileName);
                // >= 7% margin on 300x300 => [21, 279]
                AssertOpticalMargin(bmp, 21, 279, fileName);
            }
        }
    }

    [Fact]
    public void WorkspaceManifestCsprojAndXaml_AllBrandingReferencesResolveToValidAssets()
    {
        string msixDir = Path.Combine(E2ERepoPaths.RepoRoot, "packaging", "msix");
        string manifestPath = Path.Combine(msixDir, "AppxManifest.xml");
        Assert.True(File.Exists(manifestPath), $"Missing '{manifestPath}'.");

        XDocument manifestDoc = XDocument.Load(manifestPath);
        XNamespace mNs = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
        XNamespace uapNs = "http://schemas.microsoft.com/appx/manifest/uap/windows10";

        var manifestImageRefs = new List<string>();

        string? storeLogo = manifestDoc.Root?.Element(mNs + "Properties")?.Element(mNs + "Logo")?.Value.Trim();
        Assert.False(string.IsNullOrWhiteSpace(storeLogo));
        manifestImageRefs.Add(storeLogo!);

        XElement? visualElements = manifestDoc.Descendants(uapNs + "VisualElements").SingleOrDefault();
        Assert.NotNull(visualElements);
        manifestImageRefs.Add((string)visualElements.Attribute("Square150x150Logo")!);
        manifestImageRefs.Add((string)visualElements.Attribute("Square44x44Logo")!);

        XElement? defaultTile = manifestDoc.Descendants(uapNs + "DefaultTile").SingleOrDefault();
        Assert.NotNull(defaultTile);
        manifestImageRefs.Add((string)defaultTile.Attribute("Wide310x150Logo")!);
        manifestImageRefs.Add((string)defaultTile.Attribute("Square71x71Logo")!);
        manifestImageRefs.Add((string)defaultTile.Attribute("Square310x310Logo")!);

        XElement? splashScreen = manifestDoc.Descendants(uapNs + "SplashScreen").SingleOrDefault();
        Assert.NotNull(splashScreen);
        manifestImageRefs.Add((string)splashScreen.Attribute("Image")!);
        Assert.Equal("#0B1426", (string?)splashScreen.Attribute("BackgroundColor"), StringComparer.OrdinalIgnoreCase);

        Assert.Equal(7, manifestImageRefs.Count);

        foreach (string imageRef in manifestImageRefs)
        {
            string normalized = imageRef.Replace('\\', Path.DirectorySeparatorChar);
            string stem = Path.GetFileNameWithoutExtension(normalized);
            string relDir = Path.GetDirectoryName(normalized) ?? string.Empty;
            foreach (int scale in Scales)
            {
                string scalePath = Path.Combine(msixDir, relDir, $"{stem}.scale-{scale}.png");
                Assert.True(
                    File.Exists(scalePath),
                    $"AppxManifest.xml reference '{imageRef}' missing scale asset '{scalePath}'.");
            }
        }

        string appDir = Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App");
        string csprojPath = Path.Combine(appDir, "Stavefall.App.csproj");
        XDocument csprojDoc = XDocument.Load(csprojPath);
        string? appIcon = csprojDoc.Descendants("ApplicationIcon").Select(e => e.Value.Trim()).FirstOrDefault();
        Assert.False(string.IsNullOrWhiteSpace(appIcon));
        string resolvedAppIcon = Path.Combine(appDir, appIcon!.Replace('\\', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(resolvedAppIcon), $"Stavefall.App.csproj <ApplicationIcon> '{appIcon}' missing at '{resolvedAppIcon}'.");

        string mainWindowPath = Path.Combine(appDir, "MainWindow.xaml");
        string mainWindowXaml = File.ReadAllText(mainWindowPath);
        MatchCollection matches = MsAppxAssetUriPattern().Matches(mainWindowXaml);
        Assert.True(matches.Count > 0, "Expected at least one ms-appx:///Assets/... URI in MainWindow.xaml.");
        foreach (Match match in matches)
        {
            string relAsset = match.Groups["path"].Value.Replace('/', Path.DirectorySeparatorChar);
            string resolved = Path.Combine(appDir, relAsset);
            Assert.True(File.Exists(resolved), $"MainWindow.xaml URI 'ms-appx:///{match.Groups["path"].Value}' missing at '{resolved}'.");
        }

        string subclassPath = Path.Combine(appDir, "Platform", "Win32WindowSubclass.cs");
        string subclassText = File.ReadAllText(subclassPath);
        Assert.Contains("\"Assets\"", subclassText, StringComparison.Ordinal);
        Assert.Contains("\"stavefall.ico\"", subclassText, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(appDir, "Assets", "stavefall.ico")));
    }

    private static SKBitmap DecodePng(string path, int expectedWidth, int expectedHeight)
    {
        Assert.True(File.Exists(path), $"Missing image file '{path}'.");
        var info = new FileInfo(path);
        Assert.True(info.Length > 0, $"Empty image file '{path}'.");

        byte[] bytes = File.ReadAllBytes(path);
        Assert.True(
            bytes.Length >= PngSignature.Length && bytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature),
            $"File '{path}' does not have a valid PNG header.");

        SKBitmap? bitmap = SKBitmap.Decode(bytes);
        Assert.True(bitmap is not null, $"SKBitmap.Decode failed for '{path}'.");
        Assert.Equal(expectedWidth, bitmap!.Width);
        Assert.Equal(expectedHeight, bitmap.Height);
        return bitmap;
    }

    private static void AssertNonUniformPixels(SKBitmap bitmap, string label)
    {
        using SKPixmap pixmap = bitmap.PeekPixels();
        Assert.True(pixmap is not null, $"{label}: PeekPixels returned null.");
        Assert.Equal(4, pixmap!.BytesPerPixel);

        ReadOnlySpan<byte> bytes = pixmap.GetPixelSpan();
        int width = pixmap.Width;
        int height = pixmap.Height;
        int rowBytes = pixmap.RowBytes;
        Assert.True(width > 0 && height > 0, $"{label}: bitmap has zero dimensions.");

        uint first = MemoryMarshal.Read<uint>(bytes[..4]);
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<uint> row = MemoryMarshal.Cast<byte, uint>(bytes.Slice(y * rowBytes, width * 4));
            for (int x = 0; x < width; x++)
            {
                if (row[x] != first)
                {
                    return;
                }
            }
        }

        Assert.Fail($"{label}: bitmap appears completely uniform.");
    }

    private static void AssertFullyOpaque(SKBitmap bitmap, string label)
    {
        using SKPixmap pixmap = bitmap.PeekPixels();
        Assert.True(pixmap is not null, $"{label}: PeekPixels returned null.");
        Assert.True(
            pixmap!.ColorType is SKColorType.Bgra8888 or SKColorType.Rgba8888,
            $"{label}: unexpected Skia ColorType '{pixmap.ColorType}'.");

        ReadOnlySpan<byte> bytes = pixmap.GetPixelSpan();
        int width = pixmap.Width;
        int height = pixmap.Height;
        int rowBytes = pixmap.RowBytes;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row = bytes.Slice(y * rowBytes, width * 4);
            for (int x = 0; x < width; x++)
            {
                byte alpha = row[(x * 4) + 3];
                if (alpha != 255)
                {
                    Assert.Fail($"{label}: expected 100% opaque pixels (alpha == 255), found alpha={alpha} at ({x}, {y}).");
                }
            }
        }
    }

    private static void AssertOuterCornersTransparent(SKBitmap bitmap, string label)
    {
        int maxX = bitmap.Width - 1;
        int maxY = bitmap.Height - 1;
        Assert.Equal((byte)0, bitmap.GetPixel(0, 0).Alpha);
        Assert.Equal((byte)0, bitmap.GetPixel(maxX, 0).Alpha);
        Assert.Equal((byte)0, bitmap.GetPixel(0, maxY).Alpha);
        Assert.Equal((byte)0, bitmap.GetPixel(maxX, maxY).Alpha);
        _ = label;
    }

    private static void AssertSubjectCoverageInRange(SKBitmap bitmap, double minFraction, double maxFraction, string label)
    {
        using SKPixmap pixmap = bitmap.PeekPixels();
        Assert.True(pixmap is not null, $"{label}: PeekPixels returned null.");
        Assert.True(
            pixmap!.ColorType is SKColorType.Bgra8888 or SKColorType.Rgba8888,
            $"{label}: unexpected Skia ColorType '{pixmap.ColorType}'.");

        ReadOnlySpan<byte> bytes = pixmap.GetPixelSpan();
        int width = pixmap.Width;
        int height = pixmap.Height;
        int rowBytes = pixmap.RowBytes;
        int opaqueCount = 0;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row = bytes.Slice(y * rowBytes, width * 4);
            for (int x = 0; x < width; x++)
            {
                if (row[(x * 4) + 3] >= 200)
                {
                    opaqueCount++;
                }
            }
        }

        double coverage = (double)opaqueCount / (width * height);
        Assert.True(
            coverage >= minFraction && coverage <= maxFraction,
            $"{label}: opaque subject coverage (alpha >= 200) is {coverage:P2}, expected [{minFraction:P0}, {maxFraction:P0}].");
    }

    private static void AssertOpticalMargin(SKBitmap bitmap, int minCoord, int maxExclusiveCoord, string label)
    {
        using SKPixmap pixmap = bitmap.PeekPixels();
        Assert.True(pixmap is not null, $"{label}: PeekPixels returned null.");
        Assert.True(
            pixmap!.ColorType is SKColorType.Bgra8888 or SKColorType.Rgba8888,
            $"{label}: unexpected Skia ColorType '{pixmap.ColorType}'.");

        int minX = int.MaxValue;
        int minY = int.MaxValue;
        int maxX = -1;
        int maxY = -1;

        ReadOnlySpan<byte> bytes = pixmap.GetPixelSpan();
        int w = pixmap.Width;
        int h = pixmap.Height;
        int rowBytes = pixmap.RowBytes;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> row = bytes.Slice(y * rowBytes, w * 4);
            for (int x = 0; x < w; x++)
            {
                if (row[(x * 4) + 3] > 10)
                {
                    if (x < minX)
                    {
                        minX = x;
                    }

                    if (y < minY)
                    {
                        minY = y;
                    }

                    if (x > maxX)
                    {
                        maxX = x;
                    }

                    if (y > maxY)
                    {
                        maxY = y;
                    }
                }
            }
        }

        Assert.True(maxX >= 0, $"{label}: no non-transparent pixels found (alpha > 10).");
        Assert.True(
            minX >= minCoord && minY >= minCoord && (maxX + 1) <= maxExclusiveCoord && (maxY + 1) <= maxExclusiveCoord,
            $"{label}: bounding box [{minX}, {minY}, {maxX + 1}, {maxY + 1}] violates optical margin [{minCoord}, {maxExclusiveCoord}].");
    }

    private static void AssertSplashScreenOuterBackground(SKBitmap bitmap, SKColor expectedBg, string label)
    {
        SKColor[] corners =
        [
            bitmap.GetPixel(0, 0),
            bitmap.GetPixel(bitmap.Width - 1, 0),
            bitmap.GetPixel(0, bitmap.Height - 1),
            bitmap.GetPixel(bitmap.Width - 1, bitmap.Height - 1)
        ];

        foreach (SKColor c in corners)
        {
            Assert.True(
                Math.Abs(c.Red - expectedBg.Red) <= 2 &&
                Math.Abs(c.Green - expectedBg.Green) <= 2 &&
                Math.Abs(c.Blue - expectedBg.Blue) <= 2,
                $"{label}: SplashScreen corner RGB ({c.Red},{c.Green},{c.Blue}) does not match expected ({expectedBg.Red},{expectedBg.Green},{expectedBg.Blue}).");
        }
    }

    private static void AssertContrastPasses(SKBitmap bitmap, SKColor bgColor, string bgLabel, string label)
    {
        using SKPixmap pixmap = bitmap.PeekPixels();
        Assert.True(pixmap is not null, $"{label}: PeekPixels returned null.");
        Assert.True(
            pixmap!.ColorType is SKColorType.Bgra8888 or SKColorType.Rgba8888,
            $"{label}: unexpected Skia ColorType '{pixmap.ColorType}'.");

        bool isBgra = pixmap.ColorType == SKColorType.Bgra8888;
        double bgLum = ComputeRelativeLuminance(bgColor.Red, bgColor.Green, bgColor.Blue);
        ReadOnlySpan<byte> bytes = pixmap.GetPixelSpan();
        int width = pixmap.Width;
        int height = pixmap.Height;
        int rowBytes = pixmap.RowBytes;

        int subjectCount = 0;
        int passCount = 0;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row = bytes.Slice(y * rowBytes, width * 4);
            for (int x = 0; x < width; x++)
            {
                int offset = x * 4;
                byte alpha = row[offset + 3];
                if (alpha < 200)
                {
                    continue;
                }

                byte r = isBgra ? row[offset + 2] : row[offset];
                byte g = row[offset + 1];
                byte b = isBgra ? row[offset] : row[offset + 2];

                subjectCount++;
                double a = alpha / 255.0;
                double compR = (r * a) + (bgColor.Red * (1.0 - a));
                double compG = (g * a) + (bgColor.Green * (1.0 - a));
                double compB = (b * a) + (bgColor.Blue * (1.0 - a));
                double fgLum = ComputeRelativeLuminance(compR, compG, compB);

                double lighter = Math.Max(fgLum, bgLum);
                double darker = Math.Min(fgLum, bgLum);
                double ratio = (lighter + 0.05) / (darker + 0.05);
                if (ratio >= 3.0)
                {
                    passCount++;
                }
            }
        }

        Assert.True(subjectCount > 0, $"{label}: no subject pixels (alpha >= 200) found for contrast check.");
        double passFraction = (double)passCount / subjectCount;
        Assert.True(
            passFraction >= 0.50,
            $"{label}: WCAG contrast >= 3.0:1 against {bgLabel} covers {passFraction:P1} of subject pixels (expected >= 50%).");
    }

    private static double ComputeRelativeLuminance(double r255, double g255, double b255)
    {
        double r = LinearizeChannel(r255 / 255.0);
        double g = LinearizeChannel(g255 / 255.0);
        double b = LinearizeChannel(b255 / 255.0);
        return (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
    }

    private static double LinearizeChannel(double c)
        => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    private static double ComputeMeanAbsoluteChannelDifference(SKBitmap first, SKBitmap second)
    {
        Assert.Equal(first.Width, second.Width);
        Assert.Equal(first.Height, second.Height);

        using SKPixmap pixA = first.PeekPixels();
        using SKPixmap pixB = second.PeekPixels();
        Assert.NotNull(pixA);
        Assert.NotNull(pixB);
        Assert.Equal(pixA!.ColorType, pixB!.ColorType);

        ReadOnlySpan<byte> bytesA = pixA.GetPixelSpan();
        ReadOnlySpan<byte> bytesB = pixB.GetPixelSpan();
        int width = pixA.Width;
        int height = pixA.Height;
        int rowBytesA = pixA.RowBytes;
        int rowBytesB = pixB.RowBytes;

        long totalDiff = 0;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> rowA = bytesA.Slice(y * rowBytesA, width * 4);
            ReadOnlySpan<byte> rowB = bytesB.Slice(y * rowBytesB, width * 4);
            for (int i = 0; i < width * 4; i++)
            {
                totalDiff += Math.Abs(rowA[i] - rowB[i]);
            }
        }

        return (double)totalDiff / ((long)width * height * 4);
    }

    [GeneratedRegex(@"ms-appx:///(?<path>Assets/[^""'\s<>]+)")]
    private static partial Regex MsAppxAssetUriPattern();
}
