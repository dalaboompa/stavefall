using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier2;

[Collection("MemoryAndPackagingSerial")]
public sealed class AreaGPerformanceAndMemoryBoundaryTests
{
    [AvaloniaFact]
    public void T2_G_01_Dense3000And5000NoteWorkloads_ZeroQueueDropAndZeroAllocStepFrame()
    {
        using var harness = new E2EAppHarness("t2_g_01");
        byte[] denseBytes = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 120, notesPerBar: 24, tracks: 2);
        harness.ImportFixture("dense_2880.mid", denseBytes);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        // Emit rapid 10-note chord burst through MockMidiInput -> MidiInputQueue, then release keys
        for (int i = 0; i < 10; i++)
        {
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, (byte)(48 + i * 2), 90, MidiEventKind.NoteOn));
        }
        Assert.Equal(0, harness.DeviceManager.InputQueue.DroppedCount);
        harness.StepAndPump();
        for (int i = 0; i < 10; i++)
        {
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x80, (byte)(48 + i * 2), 0, MidiEventKind.NoteOff));
        }
        harness.StepAndPump();

        long stepAlloc = PerformanceProbe.MeasureSteadyStateAllocations(
            warmup: () =>
            {
                harness.Clock.AdvanceMs(30.0);
                harness.ViewModel.StepFrame(harness.Clock.NowTicks);
                harness.Clock.AdvanceMs(5.0);
                harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            },
            measuredIteration: () =>
            {
                for (int i = 0; i < 15; i++)
                {
                    harness.Clock.AdvanceMs(2.0);
                    harness.ViewModel.StepFrame(harness.Clock.NowTicks);
                }
            });
        Assert.Equal(0L, stepAlloc);

        // Also exercise 5,000-note single-track pitch-split piece in Listen & PlayAlong modes
        byte[] largeSingleBytes = MidiFixtureBuilder.BuildLargeSingleTrackMidi(noteCount: 5000);
        harness.ImportFixture("large_5000.mid", largeSingleBytes);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        long singleTrackAlloc = PerformanceProbe.MeasureSteadyStateAllocations(
            warmup: () =>
            {
                harness.Clock.AdvanceMs(40.0);
                harness.ViewModel.StepFrame(harness.Clock.NowTicks);
                harness.Clock.AdvanceMs(5.0);
                harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            },
            measuredIteration: () =>
            {
                for (int i = 0; i < 15; i++)
                {
                    harness.Clock.AdvanceMs(2.0);
                    harness.ViewModel.StepFrame(harness.Clock.NowTicks);
                }
            });
        Assert.Equal(0L, singleTrackAlloc);

        harness.ViewModel.Practice.StopCommand.Execute(null);
        harness.StepAndPump(500.0);
        Assert.False(harness.ViewModel.ShouldContinueRendering());
    }

    [AvaloniaFact]
    [Trait("Category", "PerformanceTarget")]
    public async Task T2_G_02_DenseVsSmallScore_OffscreenSkiaRender_ConstantAllocationInvariance()
    {
        var importer = new MidiFileImporter();
        using var smallStream = new MemoryStream(MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 4, notesPerBar: 8, tracks: 2), writable: false);
        using var denseStream = new MemoryStream(MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 120, notesPerBar: 24, tracks: 2), writable: false);

        SongModel smallSong = Assert.IsType<SongModel>(importer.Import(smallStream, "Small 4-Bar").Song);
        SongModel denseSong = Assert.IsType<SongModel>(importer.Import(denseStream, "Dense 120-Bar").Song);

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);

        var falling = new FallingNotesControl { ShowNoteNames = true, IsDarkTheme = false };
        var sheet = new SheetMusicControl { ShowNoteNames = true, IsDarkTheme = false };
        var timeline = new TopTimelineControl { IsDarkTheme = false };
        var chart = new AccuracyChartControl { IsDarkTheme = false };

        DateTime baseUtc = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        PracticeRunResult[] smallRuns = Enumerable.Range(0, 3)
            .Select(i => new PracticeRunResult(
                $"sr-{i}", smallSong.Id, smallSong.Title, baseUtc.AddMinutes(i),
                PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100,
                80.0 + i * 5.0, 32, 26 + i, 3, 2, 1, 0, 15, new Dictionary<int, int>()))
            .ToArray();
        PracticeRunResult[] denseRuns = Enumerable.Range(0, 200)
            .Select(i => new PracticeRunResult(
                $"dr-{i}", denseSong.Id, denseSong.Title, baseUtc.AddMinutes(i),
                PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100,
                65.0 + (i % 35), 2880, 2000 + i * 2, 200, 100, 50, 2, 120, new Dictionary<int, int>()))
            .ToArray();

        async Task<(long FallingAlloc, long SheetAlloc, long TimelineAlloc, long ChartAlloc)> MeasureForSongAsync(
            SongModel s,
            PracticeRunResult[] runs)
        {
            engine.LoadSong(s);
            engine.SetMode(PracticeMode.Listen);
            engine.Play();
            clock.AdvanceMs(200.0);
            engine.Update(clock.NowTicks);
            QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(s, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

            falling.SetEngine(engine);
            sheet.SetEngine(engine);
            sheet.NotifyScoreChanged(score);
            timeline.SetEngine(engine);
            chart.SetRuns(runs, runs.Max(r => r.AccuracyPercent));

            // Warm up Skia caches
            await PerformanceProbe.RenderControlOffscreenAsync(falling, 1280, 400);
            await PerformanceProbe.RenderControlOffscreenAsync(sheet, 1280, 320);
            await PerformanceProbe.RenderControlOffscreenAsync(timeline, 1280, 44);
            await PerformanceProbe.RenderControlOffscreenAsync(chart, 900, 220);

            clock.AdvanceMs(16.0);
            engine.Update(clock.NowTicks);
            OffscreenRenderResult fRes = await PerformanceProbe.RenderControlOffscreenAsync(falling, 1280, 400);
            OffscreenRenderResult sRes = await PerformanceProbe.RenderControlOffscreenAsync(sheet, 1280, 320);
            OffscreenRenderResult tRes = await PerformanceProbe.RenderControlOffscreenAsync(timeline, 1280, 44);
            OffscreenRenderResult cRes = await PerformanceProbe.RenderControlOffscreenAsync(chart, 900, 220);

            Assert.True(fRes.HasNonUniformPixels && fRes.NonZeroAlphaPixelCount > 100, $"FallingNotesControl invalid render for '{s.Title}'.");
            Assert.True(sRes.HasNonUniformPixels && sRes.NonZeroAlphaPixelCount > 100, $"SheetMusicControl invalid render for '{s.Title}'.");
            Assert.True(tRes.HasNonUniformPixels && tRes.NonZeroAlphaPixelCount > 100, $"TopTimelineControl invalid render for '{s.Title}'.");
            Assert.True(cRes.HasNonUniformPixels && cRes.NonZeroAlphaPixelCount > 100, $"AccuracyChartControl invalid render for '{s.Title}'.");

            return (fRes.AllocBytes, sRes.AllocBytes, tRes.AllocBytes, cRes.AllocBytes);
        }

        (long smallFalling, long smallSheet, long smallTimeline, long smallChart) = await MeasureForSongAsync(smallSong, smallRuns);
        (long denseFalling, long denseSheet, long denseTimeline, long denseChart) = await MeasureForSongAsync(denseSong, denseRuns);

        // O(1) allocation invariance: rendering a 2,880-note score / 200-run chart must not allocate per-note,
        // per-bar, or per-run bytes beyond the constant DrawingContextHelper call overhead.
        const long maxCallOverheadBytes = 4096L;
        Assert.True(smallFalling <= maxCallOverheadBytes && denseFalling <= maxCallOverheadBytes,
            $"FallingNotesControl constant call allocation exceeded {maxCallOverheadBytes} B: small={smallFalling} B, dense={denseFalling} B.");
        Assert.True(smallSheet <= maxCallOverheadBytes && denseSheet <= maxCallOverheadBytes,
            $"SheetMusicControl constant call allocation exceeded {maxCallOverheadBytes} B: small={smallSheet} B, dense={denseSheet} B.");
        Assert.True(smallTimeline <= maxCallOverheadBytes && denseTimeline <= maxCallOverheadBytes,
            $"TopTimelineControl constant call allocation exceeded {maxCallOverheadBytes} B: small={smallTimeline} B, dense={denseTimeline} B.");
        Assert.True(smallChart <= maxCallOverheadBytes && denseChart <= maxCallOverheadBytes,
            $"AccuracyChartControl constant call allocation exceeded {maxCallOverheadBytes} B: small={smallChart} B, dense={denseChart} B.");

        Assert.True(
            Math.Abs(denseFalling - smallFalling) <= 1024L,
            $"FallingNotesControl allocation scaled with score size: small={smallFalling} B, dense={denseFalling} B.");
        Assert.True(
            Math.Abs(denseSheet - smallSheet) <= 1024L,
            $"SheetMusicControl allocation scaled with score size: small={smallSheet} B, dense={denseSheet} B.");
        Assert.True(
            Math.Abs(denseTimeline - smallTimeline) <= 1024L,
            $"TopTimelineControl allocation scaled with score size: small={smallTimeline} B, dense={denseTimeline} B.");
        Assert.True(
            Math.Abs(denseChart - smallChart) <= 1024L,
            $"AccuracyChartControl allocation scaled with run count: small={smallChart} B, dense={denseChart} B.");
    }

    [AvaloniaFact]
    public void T2_G_03_RapidViewModeSwitchesAndRepeatedSongLoads_BoundedHeapDelta()
    {
        using var harness = new E2EAppHarness("t2_g_03");
        LibrarySongItemViewModel songA = harness.ImportFixture("song_a.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(24, 12, 2));
        LibrarySongItemViewModel songB = harness.ImportFixture("song_b.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(32, 16, 2));
        LibrarySongItemViewModel songC = harness.ImportSample("tempo_and_meter_changes.mid");
        LibrarySongItemViewModel[] songs = [songA, songB, songC];

        ViewModeOption fallingMode = harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.FallingNotes);
        ViewModeOption sheetMode = harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SheetMusic);
        ViewModeOption splitMode = harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);
        ViewModeOption[] modes = [fallingMode, sheetMode, splitMode];

        MainWindow window = harness.CreateWindow();
        try
        {
            // Warmup 5 loads + mode switches so JIT and Skia caches stabilize before heap measurement
            for (int i = 0; i < 5; i++)
            {
                harness.ViewModel.Library.SelectedSong = songs[i % songs.Length];
                harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
                harness.ViewModel.Practice.SelectedViewMode = modes[i % modes.Length];
                Dispatcher.UIThread.RunJobs();
            }

            using (var warmFrame = HeadlessUiProbe.CaptureFrame(window))
            {
                Assert.NotNull(warmFrame);
            }

            long heapDelta = PerformanceProbe.MeasureHeapDeltaBytes(() =>
            {
                for (int loadIdx = 0; loadIdx < 15; loadIdx++)
                {
                    harness.ViewModel.Library.SelectedSong = songs[loadIdx % songs.Length];
                    harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
                    harness.ViewModel.Practice.SelectedViewMode = splitMode;
                    Dispatcher.UIThread.RunJobs();
                }

                for (int sw = 0; sw < 20; sw++)
                {
                    harness.ViewModel.Practice.SelectedViewMode = modes[sw % modes.Length];
                    Dispatcher.UIThread.RunJobs();
                    using var frame = HeadlessUiProbe.CaptureFrame(window);
                    Assert.Equal(1280, frame.PixelSize.Width);
                }
            });

            const long maxAllowedGrowth = 4L * 1024 * 1024;
            Assert.True(
                heapDelta < maxAllowedGrowth,
                $"Expected zero retained leak across 15 song loads + 20 mode switches (< 4 MB), got {heapDelta} bytes.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Category", "PerformanceTarget")]
    public void T2_G_04_LazyQuantization_DeferredInFallingNotesUntilSheetOrSplitView()
    {
        using var harness = new E2EAppHarness("t2_g_04");
        harness.ImportFixture("lazy_dense.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 120, notesPerBar: 24, tracks: 2));

        // Ensure default FallingNotes mode before loading into Practice
        ViewModeOption fallingMode = harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.FallingNotes);
        ViewModeOption sheetMode = harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SheetMusic);
        ViewModeOption splitMode = harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);
        harness.ViewModel.Practice.SelectedViewMode = fallingMode;

        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        Assert.True(harness.ViewModel.Practice.HasLoadedSong);
        Assert.Null(harness.ViewModel.Practice.CurrentQuantizedScore);

        // Switching to SheetMusic materializes CurrentQuantizedScore lazily
        harness.ViewModel.Practice.SelectedViewMode = sheetMode;
        QuantizedScore? sheetScore = harness.ViewModel.Practice.CurrentQuantizedScore;
        Assert.NotNull(sheetScore);
        Assert.Equal(120, sheetScore!.Measures.Count);

        // Reloading back in FallingNotes clears/defers score until SplitView is activated
        harness.ViewModel.Practice.SelectedViewMode = fallingMode;
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        Assert.Null(harness.ViewModel.Practice.CurrentQuantizedScore);

        harness.ViewModel.Practice.SelectedViewMode = splitMode;
        Assert.NotNull(harness.ViewModel.Practice.CurrentQuantizedScore);
        Assert.Equal(120, harness.ViewModel.Practice.CurrentQuantizedScore!.Measures.Count);
    }

    [AvaloniaTheory]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    [InlineData(1024, 640)]
    [InlineData(24, 24)]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    public async Task T2_G_05_EdgeCanvasSizes_SupportedAndDegenerateBounds_RenderCleanly(int width, int height)
    {
        using var harness = new E2EAppHarness("t2_g_05");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(120.0);

        SongModel song = Assert.IsType<SongModel>(harness.Engine.CurrentSong);
        QuantizedScore score = Assert.IsType<QuantizedScore>(harness.ViewModel.Practice.CurrentQuantizedScore);

        var falling = new FallingNotesControl { ShowNoteNames = true, IsDarkTheme = true };
        falling.SetEngine(harness.Engine);

        var sheet = new SheetMusicControl { ShowNoteNames = true, IsDarkTheme = true };
        sheet.SetEngine(harness.Engine);
        sheet.NotifyScoreChanged(score);

        var timeline = new TopTimelineControl { IsDarkTheme = true };
        timeline.SetEngine(harness.Engine);

        var chart = new AccuracyChartControl { IsDarkTheme = true };
        DateTime baseUtc = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        chart.SetRuns(
            [
                new PracticeRunResult("r1", song.Id, song.Title, baseUtc, PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 90.0, 32, 29, 2, 1, 0, 0, 29, new Dictionary<int, int>())
            ],
            90.0);

        OffscreenRenderResult fallingRes = await PerformanceProbe.RenderControlOffscreenAsync(falling, width, Math.Max(0, height / 2));
        OffscreenRenderResult sheetRes = await PerformanceProbe.RenderControlOffscreenAsync(sheet, width, Math.Max(0, height / 2));
        OffscreenRenderResult timelineRes = await PerformanceProbe.RenderControlOffscreenAsync(timeline, width, Math.Min(44, height));
        OffscreenRenderResult chartRes = await PerformanceProbe.RenderControlOffscreenAsync(chart, width, Math.Min(220, height));

        if (width >= 1024)
        {
            Assert.True(fallingRes.HasNonUniformPixels);
            Assert.True(sheetRes.HasNonUniformPixels);
            Assert.True(timelineRes.HasNonUniformPixels);
            Assert.True(chartRes.HasNonUniformPixels);

            MainWindow window = harness.CreateWindow(width: width, height: height);
            try
            {
                HeadlessUiProbe.AssertControlBoundsFitWindow(
                    window,
                    "PracticeWorkspace",
                    ["TimelineControl", "SheetMusicCanvas", "FallingNotesCanvas"],
                    width,
                    height);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void T2_G_06_IdleRenderingConvergence_AllIdleStatesReturnFalse()
    {
        using var harness = new E2EAppHarness("t2_g_06");
        MainWindow window = harness.CreateWindow();
        try
        {
            // 1. Initial empty Library state
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            // 2. Loaded song in Practice while Stopped
            harness.ImportSample("simple_two_hands.mid");
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.CountInEnabled = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            // 3. Playing -> Paused -> Stopped
            harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump(150.0);
            Assert.True(harness.ViewModel.ShouldContinueRendering());

            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null); // Pause
            harness.StepAndPump(500.0);
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            harness.ViewModel.Practice.StopCommand.Execute(null);
            harness.StepAndPump(500.0);
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            // 4. NoteOn -> NoteOff -> Flash decay
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
            harness.StepAndPump();
            Assert.True(harness.ViewModel.ShouldContinueRendering());

            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
            harness.StepAndPump(500.0);
            Assert.False(harness.ViewModel.ShouldContinueRendering());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Category", "PerformanceTarget")]
    public void T2_G_07_HeldKeyAfterFlashDecay_AndNonPracticeTab_DoesNotSpinIdleRenderLoop()
    {
        using var harness = new E2EAppHarness("t2_g_07");
        harness.ImportSample("c_major_scale.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;

        MainWindow window = harness.CreateWindow();
        try
        {
            // Emit NoteOn without NoteOff while Stopped (simulates stuck key / resting hand).
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 95, MidiEventKind.NoteOn));
            harness.StepAndPump();
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]);

            // Advance well past flash decay while Stopped and switch off Practice tab.
            harness.StepAndPump(1500.0);
            harness.ViewModel.NavigateToLibraryCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.False(
                harness.ViewModel.ShouldContinueRendering(),
                "Expected ShouldContinueRendering() to stop spinning once key flashes decayed in Stopped/non-Practice state.");

            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
            harness.StepAndPump(200.0);
            Assert.False(harness.Engine.Snapshot.ActiveInputKeys[60]);
            Assert.False(harness.ViewModel.ShouldContinueRendering());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T2_G_08_InvalidAndCorruptMidiBatch_GracefulHandlingWithoutTempOrLibraryLeak()
    {
        using var harness = new E2EAppHarness("t2_g_08");
        using var fixtureDir = new IsolatedTempDir("t2_g_08_bad");

        string truncatedPath = fixtureDir.WriteBytes("truncated.mid", MidiFixtureBuilder.BuildTruncatedSmf());
        string format2Path = fixtureDir.WriteBytes("format2.mid", MidiFixtureBuilder.BuildFormat2Smf());
        string smptePath = fixtureDir.WriteBytes("smpte.mid", MidiFixtureBuilder.BuildSmpteDivisionSmf());
        string metaOnlyPath = fixtureDir.WriteBytes("meta_only.mid", MidiFixtureBuilder.BuildMetaOnlyZeroNoteSmf());
        string drumOnlyPath = fixtureDir.WriteBytes("drum_only.mid", MidiFixtureBuilder.BuildChannel10OnlyMidi());
        string emptyPath = fixtureDir.WriteBytes("empty.mid", []);
        string garbagePath = fixtureDir.WriteBytes("garbage.mid", [0x01, 0x02, 0x03, 0x04, 0xFF, 0x00]);
        string missingPath = fixtureDir.GetPath("does_not_exist.mid");

        string[] invalidPaths =
        [
            truncatedPath,
            format2Path,
            smptePath,
            metaOnlyPath,
            drumOnlyPath,
            emptyPath,
            garbagePath,
            missingPath
        ];

        var importer = new MidiFileImporter();
        for (int round = 0; round < 3; round++)
        {
            foreach (string badPath in invalidPaths)
            {
                SongImportResult directResult = importer.Import(badPath);
                Assert.False(directResult.IsSuccess);
                Assert.Null(directResult.Song);
                Assert.False(string.IsNullOrWhiteSpace(directResult.ErrorMessage));
            }

            int importedCount = harness.ViewModel.Library.ImportFiles(invalidPaths);
            Assert.Equal(0, importedCount);
            Assert.True(harness.ViewModel.Library.HasBanner);
            Assert.True(harness.ViewModel.Library.IsBannerError);
        }

        Assert.Empty(harness.ViewModel.Library.Songs);
        Assert.Empty(harness.LibraryService.GetAll());
        Assert.Empty(Directory.GetFiles(harness.LibraryDirectory, "*.tmp"));
        Assert.Empty(Directory.GetFiles(harness.LibraryDirectory, "*.mid"));
    }
}
