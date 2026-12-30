using System.Diagnostics;
using System.Text;
using SkiaSharp;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tools;

/// <summary>
/// Generates the full matrix of Microsoft Store and visual-verification screenshots from an isolated WinUI 3
/// <c>Stavefall.App</c> instance using WinUI 3 <c>RenderTargetBitmap</c> with software Skia canvas
/// (<c>STAVEFALL_SOFTWARE_CANVAS=1</c>), working reliably even on locked desktops or headless CI.
/// Does nothing unless <c>STAVEFALL_STORE_SCREENSHOTS_DIR</c> names an output folder:
/// <code>
/// $env:STAVEFALL_STORE_SCREENSHOTS_DIR = "$PWD\artifacts\store-screenshots"
/// dotnet test tests\Stavefall.E2E.Tests -c Release -p:Platform=x64 --filter Category=StoreScreenshots
/// </code>
/// </summary>
public sealed class StoreScreenshots
{
    private const string OutputDirVariable = "STAVEFALL_STORE_SCREENSHOTS_DIR";
    private const string LocalizedShowcaseDirVariable = "STAVEFALL_LOCALIZED_SHOWCASE_DIR";
    private const string LocalizedLanguagesVariable = "STAVEFALL_STORE_SCREENSHOTS_LANGUAGES";
    private const string DocsImagesDirVariable = "STAVEFALL_DOCS_IMAGES_DIR";

    private static readonly string[] ShowcaseLanguageTags =
    [
        "en-US",
        "zh-CN",
        "ja-JP",
        "ko-KR",
        "es-ES",
        "fr-FR",
        "de-DE",
        "ar-SA"
    ];

    private static readonly string[] ShowcaseSlideFileNames =
    [
        "01-split-view-wait-mode.png",
        "02-falling-notes-built-in-audio.png",
        "03-sheet-music-live-feedback.png",
        "04-song-library-search-sort.png",
        "05-musicxml-fingerings.png",
        "06-smart-practice-drills.png",
        "07-progress-and-privacy.png",
        "08-auto-fingering.png"
    ];

    private static readonly (string FileName, int Width, int Height)[] ExpectedScreenshots =
    [
        ("01-library.png", 1920, 1080),
        ("01-library-dark.png", 1920, 1080),
        ("02-falling-notes.png", 1920, 1080),
        ("02-falling-notes-light.png", 1920, 1080),
        ("03-wait-mode.png", 1920, 1080),
        ("03-wait-mode-dark.png", 1920, 1080),
        ("04-sheet-music.png", 1920, 1080),
        ("04-sheet-music-dark.png", 1920, 1080),
        ("05-progress.png", 1920, 1080),
        ("05-progress-dark.png", 1920, 1080),
        ("06-settings.png", 1920, 1080),
        ("06-settings-dark.png", 1920, 1080),
        ("07-nav-expanded.png", 1920, 1080),
        ("08-midi-flyout.png", 1920, 1080),
        ("08-midi-flyout-dark.png", 1920, 1080),
        ("09-practice-options.png", 1920, 1080),
        ("10-calibration-dialog.png", 1920, 1080),
        ("11-post-run-summary.png", 1920, 1080),
        ("12-shortcuts-help.png", 1920, 1080),
        ("13-narrow-library.png", 1080, 1020),
        ("14-narrow-practice-options.png", 1080, 1020),
        ("15-narrow-progress.png", 1080, 1020),
        ("16-narrow-settings.png", 1080, 1020),
        ("17-narrow-min-library.png", 900, 1020),
        ("18-musicxml-fingering.png", 1920, 1080),
        ("18-musicxml-fingering-dark.png", 1920, 1080),
        ("19-settings-language.png", 1920, 1080),
        ("20-settings-backup-about.png", 1920, 1080),
        ("21-rtl-library.png", 1920, 1080),
        ("22-rtl-practice-split.png", 1920, 1080),
        ("23-rtl-settings.png", 1920, 1080),
        ("24-rtl-post-run-summary.png", 1920, 1080),
        ("25-rtl-progress.png", 1920, 1080),
        ("26-auto-fingering.png", 1920, 1080)
    ];

    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    private sealed class EnvVarRequiredFactAttribute : FactAttribute
    {
        private readonly string _envVarName;

        public EnvVarRequiredFactAttribute(string envVarName)
        {
            _envVarName = envVarName;
        }

        public override string? Skip
        {
            get => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(_envVarName))
                ? $"Opt-in visual generator: set environment variable '{_envVarName}' to execute."
                : base.Skip;
            set => base.Skip = value;
        }
    }

    [EnvVarRequiredFact(OutputDirVariable)]
    [Trait("Category", "StoreScreenshots")]
    public void GenerateStoreScreenshots()
    {
        string? outputDir = Environment.GetEnvironmentVariable(OutputDirVariable);
        Assert.False(
            string.IsNullOrWhiteSpace(outputDir),
            $"Environment variable '{OutputDirVariable}' must be set to execute {nameof(GenerateStoreScreenshots)}.");

        string fullOutputDir = Path.GetFullPath(outputDir!);
        Directory.CreateDirectory(fullOutputDir);

        using var sandbox = new IsolatedTempDir("winui_store_shots");
        string repoRoot = E2ERepoPaths.RepoRoot;
        string appCsproj = Path.Combine(repoRoot, "src", "Stavefall.App", "Stavefall.App.csproj");
        string hookedDir = sandbox.GetPath("hooked-app");
        Directory.CreateDirectory(hookedDir);

        // Build an isolated benchmark-hooked WinUI 3 app into the temp sandbox so dist/ stays 100% hook-free.
        string dotnetExe = ResolveDotNetExe();
        string noRestore = File.Exists(Path.Combine(repoRoot, "src", "Stavefall.App", "obj", "project.assets.json"))
            ? "--no-restore "
            : string.Empty;
        (int buildExit, string buildOut) = RunProcess(
            dotnetExe,
            $"publish \"{appCsproj}\" -c Release -r win-x64 -p:Platform=x64 {noRestore}--self-contained false -p:PublishReadyToRun=false -p:EnableBenchmarkHook=true -p:NuGetAudit=false -o \"{hookedDir}\" -m:1 --disable-build-servers",
            repoRoot,
            environment: null,
            timeoutMs: 120_000);
        Assert.True(buildExit == 0, $"Hooked Stavefall.App build failed (exit {buildExit}):\n{buildOut}");

        string exePath = Path.Combine(hookedDir, "Stavefall.App.exe");
        Assert.True(File.Exists(exePath), $"Expected hooked Stavefall.App.exe at '{exePath}'.");

        // Seed starter songs + realistic multi-day practice history in an isolated data dir.
        string dataDir = sandbox.GetPath("store_data");
        string starterDir = Path.Combine(repoRoot, "src", "Stavefall.App", "Assets", "StarterSongs");
        string[] starterFiles = Directory.Exists(starterDir)
            ? Directory.GetFiles(starterDir, "*.mid").Order(StringComparer.Ordinal).ToArray()
            : [E2ERepoPaths.GetSamplePath("simple_two_hands.mid")];

        LiveProcessProbe.SeedDataDirectory(
            dataDir,
            new AppSettings
            {
                Theme = "Light",
                PracticeMode = PracticeMode.Wait,
                OutputMode = MidiOutputMode.BuiltInPiano,
                HasSeenAutoFingeringTip = true
            },
            starterFiles);
        SeedPracticeHistory(dataDir);
        SeedMusicXmlFingeringFixture(dataDir, sandbox);

        string telemetryPath = sandbox.GetPath("screenshots_telemetry.json");
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["STAVEFALL_DATA_DIR"] = dataDir,
            ["LOCALAPPDATA"] = dataDir,
            ["APPDATA"] = dataDir,
            ["STAVEFALL_SOFTWARE_CANVAS"] = "1",
            ["STAVEFALL_BENCHMARK_SCENARIO"] = "store_screenshots",
            ["STAVEFALL_STORE_SCREENSHOTS_DIR"] = fullOutputDir,
            ["STAVEFALL_BENCHMARK_TELEMETRY_PATH"] = telemetryPath
        };
        if (LiveProcessProbe.ResolveDotNet10Root() is { Length: > 0 } dotnetRoot)
        {
            env["DOTNET_ROOT"] = dotnetRoot;
        }

        (int appExit, string appOut) = RunProcess(exePath, string.Empty, hookedDir, env, timeoutMs: 120_000);
        string telemetryText = File.Exists(telemetryPath) ? File.ReadAllText(telemetryPath) : string.Empty;
        Assert.True(
            appExit == 0 && !telemetryText.Contains("\"error\"", StringComparison.Ordinal),
            $"Store screenshot capture failed (exit={appExit}).\nTelemetry:\n{telemetryText}\nOutput:\n{appOut}");

        foreach ((string fileName, int expectedWidth, int expectedHeight) in ExpectedScreenshots)
        {
            string pngPath = Path.Combine(fullOutputDir, fileName);
            Assert.True(File.Exists(pngPath), $"Missing Store screenshot '{pngPath}'.");
            Assert.True(new FileInfo(pngPath).Length > 8192, $"Store screenshot '{pngPath}' is unexpectedly small.");

            using SKBitmap bitmap = SKBitmap.Decode(pngPath);
            Assert.NotNull(bitmap);
            Assert.Equal(expectedWidth, bitmap.Width);
            Assert.Equal(expectedHeight, bitmap.Height);
            Assert.True(HasNonUniformPixels(bitmap), $"Store screenshot '{pngPath}' appears blank/uniform.");
        }

        ExportStoreShowcaseSlides(fullOutputDir);

        string? docsImagesDir = Environment.GetEnvironmentVariable(DocsImagesDirVariable);
        if (!string.IsNullOrWhiteSpace(docsImagesDir))
        {
            ExportDocsImages(fullOutputDir, Path.GetFullPath(docsImagesDir));
        }
    }

    [EnvVarRequiredFact(LocalizedShowcaseDirVariable)]
    [Trait("Category", "LocalizedStoreShowcase")]
    public void GenerateLocalizedStoreShowcase()
    {
        string? outputDir = Environment.GetEnvironmentVariable(LocalizedShowcaseDirVariable);
        Assert.False(
            string.IsNullOrWhiteSpace(outputDir),
            $"Environment variable '{LocalizedShowcaseDirVariable}' must be set to execute {nameof(GenerateLocalizedStoreShowcase)}.");

        string fullOutputDir = Path.GetFullPath(outputDir!);
        Directory.CreateDirectory(fullOutputDir);

        using var sandbox = new IsolatedTempDir("winui_localized_showcase");
        string repoRoot = E2ERepoPaths.RepoRoot;
        string appCsproj = Path.Combine(repoRoot, "src", "Stavefall.App", "Stavefall.App.csproj");
        string hookedDir = sandbox.GetPath("hooked-app");
        Directory.CreateDirectory(hookedDir);

        string dotnetExe = ResolveDotNetExe();
        string noRestore = File.Exists(Path.Combine(repoRoot, "src", "Stavefall.App", "obj", "project.assets.json"))
            ? "--no-restore "
            : string.Empty;
        (int buildExit, string buildOut) = RunProcess(
            dotnetExe,
            $"publish \"{appCsproj}\" -c Release -r win-x64 -p:Platform=x64 {noRestore}--self-contained false -p:PublishReadyToRun=false -p:EnableBenchmarkHook=true -p:NuGetAudit=false -o \"{hookedDir}\" -m:1 --disable-build-servers",
            repoRoot,
            environment: null,
            timeoutMs: 120_000);
        Assert.True(buildExit == 0, $"Hooked Stavefall.App build failed (exit {buildExit}):\n{buildOut}");

        string exePath = Path.Combine(hookedDir, "Stavefall.App.exe");
        Assert.True(File.Exists(exePath), $"Expected hooked Stavefall.App.exe at '{exePath}'.");

        string dataDir = sandbox.GetPath("store_data");
        string starterDir = Path.Combine(repoRoot, "src", "Stavefall.App", "Assets", "StarterSongs");
        string[] starterFiles = Directory.Exists(starterDir)
            ? Directory.GetFiles(starterDir, "*.mid").Order(StringComparer.Ordinal).ToArray()
            : [E2ERepoPaths.GetSamplePath("simple_two_hands.mid")];

        LiveProcessProbe.SeedDataDirectory(
            dataDir,
            new AppSettings
            {
                Theme = "Light",
                PracticeMode = PracticeMode.Wait,
                OutputMode = MidiOutputMode.BuiltInPiano,
                HasSeenAutoFingeringTip = true
            },
            starterFiles);
        SeedPracticeHistory(dataDir);
        SeedMusicXmlFingeringFixture(dataDir, sandbox);

        string telemetryPath = sandbox.GetPath("localized_showcase_telemetry.json");
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["STAVEFALL_DATA_DIR"] = dataDir,
            ["LOCALAPPDATA"] = dataDir,
            ["APPDATA"] = dataDir,
            ["STAVEFALL_SOFTWARE_CANVAS"] = "1",
            ["STAVEFALL_BENCHMARK_SCENARIO"] = "localized_store_showcase",
            ["STAVEFALL_STORE_SCREENSHOTS_DIR"] = fullOutputDir,
            ["STAVEFALL_BENCHMARK_TELEMETRY_PATH"] = telemetryPath
        };
        string? requestedLangs = Environment.GetEnvironmentVariable(LocalizedLanguagesVariable);
        if (!string.IsNullOrWhiteSpace(requestedLangs))
        {
            env[LocalizedLanguagesVariable] = requestedLangs;
        }
        if (LiveProcessProbe.ResolveDotNet10Root() is { Length: > 0 } dotnetRoot)
        {
            env["DOTNET_ROOT"] = dotnetRoot;
        }

        (int appExit, string appOut) = RunProcess(exePath, string.Empty, hookedDir, env, timeoutMs: 300_000);
        string telemetryText = File.Exists(telemetryPath) ? File.ReadAllText(telemetryPath) : string.Empty;
        Assert.True(
            appExit == 0 && !telemetryText.Contains("\"error\"", StringComparison.Ordinal),
            $"Localized Store showcase generation failed (exit={appExit}).\nTelemetry:\n{telemetryText}\nOutput:\n{appOut}");

        string[] expectedLanguages = string.IsNullOrWhiteSpace(requestedLangs)
            ? ShowcaseLanguageTags
            : ShowcaseLanguageTags
                .Where(tag => requestedLangs
                    .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Contains(tag, StringComparer.OrdinalIgnoreCase))
                .ToArray();

        string showcaseRoot = Path.Combine(fullOutputDir, "store-showcase");
        foreach (string langTag in expectedLanguages)
        {
            string langDir = Path.Combine(showcaseRoot, langTag);
            foreach (string slideName in ShowcaseSlideFileNames)
            {
                string slidePath = Path.Combine(langDir, slideName);
                Assert.True(File.Exists(slidePath), $"Missing localized showcase slide '{slidePath}'.");
                Assert.True(new FileInfo(slidePath).Length > 16384, $"Localized showcase slide '{slidePath}' is unexpectedly small.");

                using SKBitmap bitmap = SKBitmap.Decode(slidePath);
                Assert.NotNull(bitmap);
                Assert.Equal(1920, bitmap.Width);
                Assert.Equal(1080, bitmap.Height);
                Assert.True(HasNonUniformPixels(bitmap), $"Localized showcase slide '{slidePath}' appears blank/uniform.");
                Assert.True(HasBannerTextContrast(bitmap), $"Localized showcase slide '{slidePath}' appears to have missing banner typography.");
            }
        }
    }

    private static void ExportStoreShowcaseSlides(string screenshotsDir)
    {
        string showcaseDir = Path.Combine(screenshotsDir, "store-showcase");
        Directory.CreateDirectory(showcaseDir);

        (string OutputFile, string SourceFile, bool IsDark, string Headline, string Subhead)[] slides =
        [
            (
                "01-split-view-wait-mode.png",
                "03-wait-mode.png",
                false,
                "Learn piano at your own pace",
                "Sheet music and falling notes stay in sync — Wait mode pauses until you play the right keys."
            ),
            (
                "02-falling-notes-built-in-audio.png",
                "02-falling-notes.png",
                true,
                "Play out of the box with Built-in Piano audio",
                "Real-time grading and sustain dynamics with USB MIDI, Bluetooth MIDI, or your computer keyboard."
            ),
            (
                "03-sheet-music-live-feedback.png",
                "04-sheet-music.png",
                false,
                "Grand-staff sheet music with live feedback",
                "Crisp Bravura engraving, smooth barline scrolling, and instant note-by-note highlights."
            ),
            (
                "04-song-library-search-sort.png",
                "01-library.png",
                false,
                "48 graded pieces, plus MIDI & MusicXML import",
                "Search and sort your library instantly, drag and drop files, and customize hand parts."
            ),
            (
                "05-musicxml-fingerings.png",
                "18-musicxml-fingering.png",
                false,
                "MusicXML scores with 1–5 fingerings",
                "Open .mid, .midi, .musicxml, and .mxl files straight from File Explorer — 100% offline."
            ),
            (
                "06-smart-practice-drills.png",
                "11-post-run-summary.png",
                false,
                "Focus on the exact bars that need work",
                "Spot mistake hotspots after every run and drill tough passages with Loop this bar and Speed Trainer."
            ),
            (
                "07-progress-and-privacy.png",
                "05-progress.png",
                false,
                "Track progress locally — 100% offline & private",
                "No account, no subscription, no ads. Export CSV history or back up your library in one click."
            ),
            (
                "08-auto-fingering.png",
                "26-auto-fingering.png",
                false,
                "Smart Auto Fingering for your hand size",
                "Generate 1–5 fingerings offline with PianoPlayer on both sheet music and falling notes."
            )
        ];

        const int canvasW = 1920;
        const int canvasH = 1080;
        const float frameW = 1522f;
        const float frameH = 856f; // Exact 16:9 ratio
        const float frameX = (canvasW - frameW) * 0.5f;
        const float frameY = 186f;
        const float cornerRadius = 16f;

        using var boldTypeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold);
        using var regularTypeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal);
        using var headlineFont = new SKFont(boldTypeface, 44f) { Subpixel = true, Edging = SKFontEdging.SubpixelAntialias };
        using var subheadFont = new SKFont(regularTypeface, 23f) { Subpixel = true, Edging = SKFontEdging.SubpixelAntialias };

        var sampling = new SKSamplingOptions(SKCubicResampler.CatmullRom);
        var frameRect = new SKRect(frameX, frameY, frameX + frameW, frameY + frameH);
        using var frameRRect = new SKRoundRect(frameRect, cornerRadius, cornerRadius);

        foreach ((string outputFile, string sourceFile, bool isDark, string headline, string subhead) in slides)
        {
            string sourcePath = Path.Combine(screenshotsDir, sourceFile);
            using SKBitmap sourceBitmap = SKBitmap.Decode(sourcePath)
                ?? throw new InvalidOperationException($"Failed to decode '{sourcePath}' for Store showcase slide.");

            using var surface = SKSurface.Create(new SKImageInfo(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Premul));
            SKCanvas canvas = surface.Canvas;

            // Subtle Fluent 2 studio backdrop gradient
            SKColor[] bgColors = isDark
                ? [new SKColor(0x0B, 0x13, 0x24), new SKColor(0x11, 0x1E, 0x35), new SKColor(0x0A, 0x11, 0x1F)]
                : [new SKColor(0xEA, 0xF2, 0xFC), new SKColor(0xF8, 0xFA, 0xFC), new SKColor(0xE8, 0xF0, 0xFB)];
            using (SKShader bgShader = SKShader.CreateLinearGradient(
                new SKPoint(0f, 0f),
                new SKPoint(canvasW, canvasH),
                bgColors,
                [0f, 0.5f, 1f],
                SKShaderTileMode.Clamp))
            using (var bgPaint = new SKPaint { Shader = bgShader, IsAntialias = true })
            {
                canvas.DrawRect(0f, 0f, canvasW, canvasH, bgPaint);
            }

            // Soft top-center radial ambient accent glow
            SKColor glowCenter = isDark ? new SKColor(0x25, 0x63, 0xEB, 0x34) : new SKColor(0x00, 0x67, 0xC0, 0x18);
            SKColor glowEdge = isDark ? new SKColor(0x25, 0x63, 0xEB, 0x00) : new SKColor(0x00, 0x67, 0xC0, 0x00);
            using (SKShader glowShader = SKShader.CreateRadialGradient(
                new SKPoint(canvasW * 0.5f, 90f),
                760f,
                [glowCenter, glowEdge],
                [0f, 1f],
                SKShaderTileMode.Clamp))
            using (var glowPaint = new SKPaint { Shader = glowShader, IsAntialias = true })
            {
                canvas.DrawRect(0f, 0f, canvasW, canvasH, glowPaint);
            }

            // Top typography band
            using (var headlinePaint = new SKPaint { Color = isDark ? new SKColor(0xF8, 0xFA, 0xFC) : new SKColor(0x0F, 0x17, 0x2A), IsAntialias = true })
            using (var subheadPaint = new SKPaint { Color = isDark ? new SKColor(0xCB, 0xD5, 0xE1) : new SKColor(0x47, 0x55, 0x69), IsAntialias = true })
            {
                canvas.DrawText(headline, canvasW * 0.5f, 82f, SKTextAlign.Center, headlineFont, headlinePaint);
                canvas.DrawText(subhead, canvasW * 0.5f, 132f, SKTextAlign.Center, subheadFont, subheadPaint);
            }

            // Soft realistic drop shadow beneath elevated rounded app window
            SKColor shadowColor = isDark ? new SKColor(0x00, 0x00, 0x00, 0x99) : new SKColor(0x0F, 0x17, 0x2A, 0x30);
            using (SKImageFilter shadowFilter = SKImageFilter.CreateDropShadowOnly(0f, 18f, 26f, 26f, shadowColor))
            using (var shadowPaint = new SKPaint { Color = shadowColor, ImageFilter = shadowFilter, IsAntialias = true })
            {
                canvas.DrawRoundRect(frameRRect, shadowPaint);
            }

            // Crisp rounded app screenshot
            canvas.Save();
            canvas.ClipRoundRect(frameRRect, SKClipOperation.Intersect, antialias: true);
            using (SKImage sourceImg = SKImage.FromBitmap(sourceBitmap))
            {
                canvas.DrawImage(sourceImg, frameRect, sampling);
            }
            canvas.Restore();

            // Hairline Fluent 2 frame stroke
            using (var borderPaint = new SKPaint
            {
                Color = isDark ? new SKColor(0xFF, 0xFF, 0xFF, 0x2E) : new SKColor(0x0F, 0x17, 0x2A, 0x24),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.5f,
                IsAntialias = true
            })
            {
                canvas.DrawRoundRect(frameRRect, borderPaint);
            }

            string outPath = Path.Combine(showcaseDir, outputFile);
            using SKImage slideImg = surface.Snapshot();
            using SKData encoded = slideImg.Encode(SKEncodedImageFormat.Png, 95);
            using FileStream fs = File.Create(outPath);
            encoded.SaveTo(fs);

            Assert.True(File.Exists(outPath) && new FileInfo(outPath).Length > 16384, $"Showcase slide '{outPath}' failed validation.");
        }
    }

    private static void ExportDocsImages(string screenshotsDir, string docsImagesDir)
    {
        Directory.CreateDirectory(docsImagesDir);

        File.Copy(
            Path.Combine(screenshotsDir, "02-falling-notes-light.png"),
            Path.Combine(docsImagesDir, "practice-falling-notes.png"),
            overwrite: true);

        File.Copy(
            Path.Combine(screenshotsDir, "03-wait-mode.png"),
            Path.Combine(docsImagesDir, "practice-split-view.png"),
            overwrite: true);

        File.Copy(
            Path.Combine(screenshotsDir, "26-auto-fingering.png"),
            Path.Combine(docsImagesDir, "practice-auto-fingering.png"),
            overwrite: true);

        using SKBitmap progress = SKBitmap.Decode(Path.Combine(screenshotsDir, "05-progress.png"))
            ?? throw new InvalidOperationException("Failed to decode 05-progress.png.");
        using SKBitmap settings = SKBitmap.Decode(Path.Combine(screenshotsDir, "06-settings-dark.png"))
            ?? throw new InvalidOperationException("Failed to decode 06-settings-dark.png.");

        const int panelW = 960;
        const int panelH = 540;
        const int pad = 24;
        const int headerH = 44;
        int canvasW = (panelW * 2) + (pad * 3);
        int canvasH = panelH + headerH + (pad * 2);

        using var surface = SKSurface.Create(new SKImageInfo(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Premul));
        SKCanvas canvas = surface.Canvas;
        canvas.Clear(new SKColor(0x1B, 0x1F, 0x27));

        using var labelTypeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold);
        using var labelFont = new SKFont(labelTypeface, 20f);
        using var labelPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var borderPaint = new SKPaint
        {
            Color = new SKColor(0x3A, 0x42, 0x52),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2f,
            IsAntialias = true
        };

        canvas.DrawText("Progress: Accuracy Trend & Run History (Light Theme)", pad, pad + 26, SKTextAlign.Left, labelFont, labelPaint);
        canvas.DrawText("Settings: MIDI, Piano Audio, Latency & Theme Controls (Dark Theme)", (pad * 2) + panelW, pad + 26, SKTextAlign.Left, labelFont, labelPaint);

        var leftRect = new SKRect(pad, pad + headerH, pad + panelW, pad + headerH + panelH);
        var rightRect = new SKRect((pad * 2) + panelW, pad + headerH, (pad * 2) + (panelW * 2), pad + headerH + panelH);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        using (SKImage leftImg = SKImage.FromBitmap(progress))
        using (SKImage rightImg = SKImage.FromBitmap(settings))
        {
            canvas.DrawImage(leftImg, leftRect, sampling);
            canvas.DrawImage(rightImg, rightRect, sampling);
        }
        canvas.DrawRect(leftRect, borderPaint);
        canvas.DrawRect(rightRect, borderPaint);

        using SKImage snapshot = surface.Snapshot();
        using SKData encoded = snapshot.Encode(SKEncodedImageFormat.Png, 95);
        using FileStream fs = File.Create(Path.Combine(docsImagesDir, "progress-and-settings.png"));
        encoded.SaveTo(fs);
    }

    private static void SeedPracticeHistory(string dataDir)
    {
        var library = new LibraryService(Path.Combine(dataDir, "Library"));
        var history = new RunHistoryStore(Path.Combine(dataDir, "History"), library);
        IReadOnlyList<LibraryEntry> songs = library.GetAll().Take(4).ToList();
        DateTime start = DateTime.UtcNow.Date.AddDays(-(songs.Count * 4) - 1);
        int run = 0;
        foreach (LibraryEntry song in songs)
        {
            for (int i = 0; i < 4; i++, run++)
            {
                double acc = Math.Min(98.0, 62.0 + (run * 3.1) + (i * 4.0));
                int notes = Math.Max(16, song.NoteCount);
                int perfect = (int)(notes * acc / 100.0 * 0.6);
                int good = (int)(notes * acc / 100.0 * 0.3);
                int ok = Math.Max(0, (int)(notes * acc / 100.0) - perfect - good);
                int miss = Math.Max(0, notes - perfect - good - ok);
                history.RecordRun(new PracticeRunResult(
                    Guid.NewGuid().ToString("N"),
                    song.Id,
                    song.Title,
                    start.AddDays(run).AddHours(17),
                    i < 2 ? PracticeMode.Wait : PracticeMode.PlayAlong,
                    i == 0 ? PracticeHand.Right : PracticeHand.Both,
                    false,
                    null,
                    null,
                    70 + (i * 10),
                    acc,
                    notes,
                    perfect,
                    good,
                    ok,
                    miss,
                    Math.Max(0, 3 - i),
                    Math.Max(4, notes / 3),
                    new Dictionary<int, int> { [2] = 1 }));
            }
        }
        history.Flush();
    }

    private static void SeedMusicXmlFingeringFixture(string dataDir, IsolatedTempDir sandbox)
    {
        string xmlPath = sandbox.GetPath("musicxml_fingering_etude.musicxml");
        File.WriteAllText(xmlPath, """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE score-partwise PUBLIC "-//Recordare//DTD MusicXML 3.1 Partwise//EN" "http://www.musicxml.org/dtds/partwise.dtd">
            <score-partwise version="3.1">
              <work><work-title>MusicXML Fingering Etude</work-title></work>
              <part-list>
                <score-part id="P1"><part-name>Piano</part-name></score-part>
              </part-list>
              <part id="P1">
                <measure number="1">
                  <attributes>
                    <divisions>4</divisions>
                    <key><fifths>0</fifths></key>
                    <time><beats>4</beats><beat-type>4</beat-type></time>
                    <staves>2</staves>
                    <clef number="1"><sign>G</sign><line>2</line></clef>
                    <clef number="2"><sign>F</sign><line>4</line></clef>
                  </attributes>
                  <note><pitch><step>C</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>1</fingering></technical></notations></note>
                  <note><pitch><step>D</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>2</fingering></technical></notations></note>
                  <note><pitch><step>E</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>3</fingering></technical></notations></note>
                  <note><chord/><pitch><step>G</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>5</fingering></technical></notations></note>
                  <note><pitch><step>F</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>4</fingering></technical></notations></note>
                  <backup><duration>16</duration></backup>
                  <note><pitch><step>C</step><octave>3</octave></pitch><duration>8</duration><type>half</type><staff>2</staff><notations><technical><fingering>5</fingering></technical></notations></note>
                  <note><chord/><pitch><step>G</step><octave>3</octave></pitch><duration>8</duration><type>half</type><staff>2</staff><notations><technical><fingering>1</fingering></technical></notations></note>
                  <note><pitch><step>F</step><octave>3</octave></pitch><duration>8</duration><type>half</type><staff>2</staff><notations><technical><fingering>3</fingering></technical></notations></note>
                  <note><chord/><pitch><step>A</step><octave>3</octave></pitch><duration>8</duration><type>half</type><staff>2</staff><notations><technical><fingering>2</fingering></technical></notations></note>
                </measure>
                <measure number="2">
                  <note><pitch><step>E</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>1</fingering></technical></notations></note>
                  <note><chord/><pitch><step>C</step><octave>5</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>5</fingering></technical></notations></note>
                  <note><pitch><step>F</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>2</fingering></technical></notations></note>
                  <note><pitch><step>G</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>3</fingering></technical></notations></note>
                  <note><pitch><step>A</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>4</fingering></technical></notations></note>
                  <backup><duration>16</duration></backup>
                  <note><pitch><step>G</step><octave>2</octave></pitch><duration>4</duration><type>quarter</type><staff>2</staff><notations><technical><fingering>5</fingering></technical></notations></note>
                  <note><pitch><step>B</step><octave>2</octave></pitch><duration>4</duration><type>quarter</type><staff>2</staff><notations><technical><fingering>4</fingering></technical></notations></note>
                  <note><pitch><step>D</step><octave>3</octave></pitch><duration>4</duration><type>quarter</type><staff>2</staff><notations><technical><fingering>2</fingering></technical></notations></note>
                  <note><pitch><step>F</step><octave>3</octave></pitch><duration>4</duration><type>quarter</type><staff>2</staff><notations><technical><fingering>1</fingering></technical></notations></note>
                  <note><chord/><pitch><step>G</step><octave>3</octave></pitch><duration>4</duration><type>quarter</type><staff>2</staff><notations><technical><fingering>3</fingering></technical></notations></note>
                </measure>
                <measure number="3">
                  <note><pitch><step>G</step><octave>4</octave></pitch><duration>2</duration><type>eighth</type><staff>1</staff><notations><technical><fingering>5</fingering></technical></notations></note>
                  <note><pitch><step>F</step><octave>4</octave></pitch><duration>2</duration><type>eighth</type><staff>1</staff><notations><technical><fingering>4</fingering></technical></notations></note>
                  <note><pitch><step>E</step><octave>4</octave></pitch><duration>2</duration><type>eighth</type><staff>1</staff><notations><technical><fingering>3</fingering></technical></notations></note>
                  <note><pitch><step>D</step><octave>4</octave></pitch><duration>2</duration><type>eighth</type><staff>1</staff><notations><technical><fingering>2</fingering></technical></notations></note>
                  <note><pitch><step>E</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>3</fingering></technical></notations></note>
                  <note><pitch><step>G</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>5</fingering></technical></notations></note>
                  <backup><duration>16</duration></backup>
                  <note><pitch><step>C</step><octave>3</octave></pitch><duration>8</duration><type>half</type><staff>2</staff><notations><technical><fingering>5</fingering></technical></notations></note>
                  <note><chord/><pitch><step>E</step><octave>3</octave></pitch><duration>8</duration><type>half</type><staff>2</staff><notations><technical><fingering>3</fingering></technical></notations></note>
                  <note><pitch><step>G</step><octave>3</octave></pitch><duration>8</duration><type>half</type><staff>2</staff><notations><technical><fingering>1</fingering></technical></notations></note>
                </measure>
                <measure number="4">
                  <note><pitch><step>F</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>4</fingering></technical></notations></note>
                  <note><pitch><step>D</step><octave>4</octave></pitch><duration>4</duration><type>quarter</type><staff>1</staff><notations><technical><fingering>2</fingering></technical></notations></note>
                  <note><pitch><step>C</step><octave>4</octave></pitch><duration>8</duration><type>half</type><staff>1</staff><notations><technical><fingering>1</fingering></technical></notations></note>
                  <note><chord/><pitch><step>E</step><octave>4</octave></pitch><duration>8</duration><type>half</type><staff>1</staff><notations><technical><fingering>3</fingering></technical></notations></note>
                  <backup><duration>16</duration></backup>
                  <note><pitch><step>G</step><octave>2</octave></pitch><duration>8</duration><type>half</type><staff>2</staff><notations><technical><fingering>5</fingering></technical></notations></note>
                  <note><chord/><pitch><step>F</step><octave>3</octave></pitch><duration>8</duration><type>half</type><staff>2</staff><notations><technical><fingering>1</fingering></technical></notations></note>
                  <note><pitch><step>C</step><octave>3</octave></pitch><duration>8</duration><type>half</type><staff>2</staff><notations><technical><fingering>5</fingering></technical></notations></note>
                  <note><chord/><pitch><step>G</step><octave>3</octave></pitch><duration>8</duration><type>half</type><staff>2</staff><notations><technical><fingering>1</fingering></technical></notations></note>
                </measure>
              </part>
            </score-partwise>
            """);

        var library = new LibraryService(Path.Combine(dataDir, "Library"));
        SongImportResult importResult = library.ImportFile(xmlPath);
        Assert.True(importResult.IsSuccess, $"Failed to import MusicXML fingering fixture: {importResult.ErrorMessage}");
        library.Flush();
    }

    private static bool HasNonUniformPixels(SKBitmap bitmap)
    {
        SKColor first = bitmap.GetPixel(16, 16);
        int distinct = 0;
        int stepX = Math.Max(1, bitmap.Width / 24);
        int stepY = Math.Max(1, bitmap.Height / 16);
        for (int y = stepY / 2; y < bitmap.Height; y += stepY)
        {
            for (int x = stepX / 2; x < bitmap.Width; x += stepX)
            {
                if (bitmap.GetPixel(x, y) != first)
                {
                    distinct++;
                    if (distinct >= 12)
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool HasBannerTextContrast(SKBitmap bitmap)
    {
        // Confirm the top banner band (y=20..168, x=180..1740) contains high-contrast foreground glyphs against the backdrop.
        SKColor bgSample = bitmap.GetPixel(24, 24);
        int bgLuma = ((bgSample.Red * 299) + (bgSample.Green * 587) + (bgSample.Blue * 114)) / 1000;
        int highContrastPixels = 0;
        for (int y = 24; y < 168; y += 2)
        {
            for (int x = 180; x < 1740; x += 4)
            {
                SKColor c = bitmap.GetPixel(x, y);
                int luma = ((c.Red * 299) + (c.Green * 587) + (c.Blue * 114)) / 1000;
                if (Math.Abs(luma - bgLuma) >= 75)
                {
                    highContrastPixels++;
                    if (highContrastPixels >= 80)
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static string ResolveDotNetExe()
    {
        string? root = LiveProcessProbe.ResolveDotNet10Root();
        if (!string.IsNullOrEmpty(root))
        {
            string candidate = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return "dotnet";
    }

    private static (int ExitCode, string Output) RunProcess(
        string fileName,
        string arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = false
        };
        if (environment is not null)
        {
            foreach ((string key, string value) in environment)
            {
                psi.Environment[key] = value;
            }
        }

        var output = new StringBuilder();
        using Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) { lock (output) { output.AppendLine(e.Data); } } };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (output) { output.AppendLine(e.Data); } } };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        if (!proc.WaitForExit(timeoutMs))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
            return (-1, output + "\n[TIMEOUT]");
        }
        proc.WaitForExit();
        return (proc.ExitCode, output.ToString());
    }
}
