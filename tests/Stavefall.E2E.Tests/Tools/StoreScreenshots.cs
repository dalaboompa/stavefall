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
    private const string DocsImagesDirVariable = "STAVEFALL_DOCS_IMAGES_DIR";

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
        ("25-rtl-progress.png", 1920, 1080)
    ];

    [Fact]
    [Trait("Category", "StoreScreenshots")]
    public void GenerateStoreScreenshots()
    {
        string? outputDir = Environment.GetEnvironmentVariable(OutputDirVariable);
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            return;
        }

        string fullOutputDir = Path.GetFullPath(outputDir);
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
            $"build \"{appCsproj}\" -c Release -p:Platform=x64 {noRestore}-p:EnableBenchmarkHook=true -p:NuGetAudit=false -o \"{hookedDir}\" -m:1 --disable-build-servers",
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
            new AppSettings { Theme = "Light", PracticeMode = PracticeMode.Wait, OutputMode = MidiOutputMode.BuiltInPiano },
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

        string? docsImagesDir = Environment.GetEnvironmentVariable(DocsImagesDirVariable);
        if (!string.IsNullOrWhiteSpace(docsImagesDir))
        {
            ExportDocsImages(fullOutputDir, Path.GetFullPath(docsImagesDir));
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

        canvas.DrawText("Progress — Accuracy Trend & Run History (Light Theme)", pad, pad + 26, SKTextAlign.Left, labelFont, labelPaint);
        canvas.DrawText("Settings — MIDI, Built-in Piano, Latency & Theme Controls (Dark Theme)", (pad * 2) + panelW, pad + 26, SKTextAlign.Left, labelFont, labelPaint);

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
