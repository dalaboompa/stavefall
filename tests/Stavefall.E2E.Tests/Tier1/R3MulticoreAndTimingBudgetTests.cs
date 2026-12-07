using System.Collections.Specialized;
using System.Diagnostics;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Practice;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.E2E.Tests.Support;
using Stavefall.Midi;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

[Collection("MemoryAndPackagingSerial")]
public sealed class R3MulticoreAndTimingBudgetTests
{
    [Trait("Category", "PerformanceTarget")]
    [Fact]
    public async Task T1_R3_01_MC1_BatchMidiLibraryImport_ParallelFasterThanSequentialAndPositiveControl()
    {
        // Positive control: normal single-file MIDI import works cleanly via LibraryService and LibraryViewModel.
        using (var singleHarness = new E2EAppHarness("t1_r3_01_pos"))
        {
            string samplePath = E2ERepoPaths.GetSamplePath("c_major_scale.mid");
            int singleImported = singleHarness.ViewModel.Library.ImportFiles([samplePath]);
            Assert.Equal(1, singleImported);
            Assert.Single(singleHarness.ViewModel.Library.Songs);
            Assert.Single(singleHarness.LibraryService.GetAll());
            Assert.False(singleHarness.ViewModel.Library.IsBannerError);
            Assert.Empty(Directory.GetFiles(singleHarness.LibraryDirectory, "*.tmp"));
        }

        // Warmup JIT for both ImportFile and ImportFilesAsync in a throwaway temp directory.
        using (var warmupDir = new IsolatedTempDir("t1_r3_01_warm"))
        {
            string warmSrc = warmupDir.WriteBytes("warm.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(16, 8, 2));
            var warmSvc = new LibraryService(warmupDir.GetPath("lib"));
            Assert.True(warmSvc.ImportFile(warmSrc).IsSuccess);
            IReadOnlyList<SongImportResult> warmBatch = await warmSvc.ImportFilesAsync([warmSrc, warmSrc]);
            Assert.Equal(2, warmBatch.Count);
            warmSvc.Flush();
        }

        const int validCount = 24;
        using var fixtureDir = new IsolatedTempDir("t1_r3_01_src");
        var validPaths = new string[validCount];
        byte[] denseBytes = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 64, notesPerBar: 16, tracks: 2);
        for (int i = 0; i < validCount; i++)
        {
            validPaths[i] = fixtureDir.WriteBytes($"repertoire_{i:D2}.mid", denseBytes);
        }

        // Sequential baseline
        using var seqDir = new IsolatedTempDir("t1_r3_01_seq");
        var seqService = new LibraryService(seqDir.GetPath("Library"));
        var seqSw = Stopwatch.StartNew();
        for (int i = 0; i < validPaths.Length; i++)
        {
            SongImportResult res = seqService.ImportFile(validPaths[i]);
            Assert.True(res.IsSuccess, res.ErrorMessage);
        }

        seqService.Flush();
        seqSw.Stop();
        Assert.Equal(validCount, seqService.GetAll().Count);

        // Parallel batch import via LibraryService.ImportFilesAsync
        using var batchDir = new IsolatedTempDir("t1_r3_01_batch");
        var batchService = new LibraryService(batchDir.GetPath("Library"));
        var batchSw = Stopwatch.StartNew();
        IReadOnlyList<SongImportResult> batchResults = await batchService.ImportFilesAsync(validPaths);
        batchSw.Stop();
        batchService.Flush();

        Assert.Equal(validCount, batchResults.Count);
        Assert.All(batchResults, r => Assert.True(r.IsSuccess, r.ErrorMessage));
        Assert.Equal(validCount, batchService.GetAll().Count);
        Assert.True(File.Exists(Path.Combine(batchService.LibraryDirectory, "library.json")));
        Assert.Empty(Directory.GetFiles(batchService.LibraryDirectory, "*.tmp"));

        if (Environment.ProcessorCount >= 2)
        {
            Assert.True(
                batchSw.Elapsed.TotalMilliseconds < seqSw.Elapsed.TotalMilliseconds,
                $"Expected parallel batch import ({batchSw.Elapsed.TotalMilliseconds:F1} ms) to be faster than sequential ({seqSw.Elapsed.TotalMilliseconds:F1} ms) on {Environment.ProcessorCount} cores.");
        }

        // Mixed valid + invalid batch through LibraryViewModel.ImportFilesAsync -> single Reset UI notification & error banner
        using var vmDir = new IsolatedTempDir("t1_r3_01_vm");
        var vmService = new LibraryService(vmDir.GetPath("Library"));
        using var vm = new LibraryViewModel(vmService, deferInitialSelectionHydration: true);

        string truncatedPath = fixtureDir.WriteBytes("bad_truncated.mid", MidiFixtureBuilder.BuildTruncatedSmf());
        string drumOnlyPath = fixtureDir.WriteBytes("bad_drum.mid", MidiFixtureBuilder.BuildChannel10OnlyMidi());
        string missingPath = fixtureDir.GetPath("missing_file.mid");

        var mixedPaths = new List<string>(validPaths.Take(16))
        {
            truncatedPath,
            drumOnlyPath,
            missingPath
        };

        var actions = new List<NotifyCollectionChangedAction>();
        vm.Songs.CollectionChanged += (_, args) => actions.Add(args.Action);

        int importedCount = await vm.ImportFilesAsync(mixedPaths);
        vmService.Flush();

        Assert.Equal(16, importedCount);
        Assert.Equal(16, vm.Songs.Count);
        Assert.Equal(16, vmService.GetAll().Count);
        Assert.Single(actions);
        Assert.Equal(NotifyCollectionChangedAction.Reset, actions[0]);
        Assert.True(vm.HasBanner);
        Assert.True(vm.IsBannerError);
        Assert.False(string.IsNullOrWhiteSpace(vm.BannerMessage));
        Assert.Empty(Directory.GetFiles(vmService.LibraryDirectory, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    public async Task T1_R3_02_MC2_SheetMusicLazyViewportFirstRender_ColdFirstFrameAndChunkCompletion()
    {
        // Warm up Skia / Bravura font on a tiny 2-bar renderer first.
        var warmupImporter = new MidiFileImporter();
        using (var warmStream = new MemoryStream(MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 2, notesPerBar: 4, tracks: 2), writable: false))
        {
            SongModel warmSong = Assert.IsType<SongModel>(warmupImporter.Import(warmStream, "Warm").Song);
            var warmClock = new FakePracticeClock();
            var warmEngine = new PracticeEngine(warmClock);
            warmEngine.LoadSong(warmSong);
            QuantizedScore warmScore = SheetMusicQuantizer.QuantizeFromSpan(warmSong, warmEngine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
            using var warmSheet = new SheetMusicRenderer { ShowNoteNames = true, IsDarkTheme = true };
            warmSheet.SetEngine(warmEngine);
            warmSheet.NotifyScoreChanged(warmScore);
            _ = PerformanceProbe.RenderOffscreen(warmSheet.DrawFrame, 1280, 320);
        }

        // Build a 240-bar dense fixture (5,760 notes, 120 chunks of 2 measures each).
        byte[] dense240 = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 240, notesPerBar: 24, tracks: 2);
        using var denseStream = new MemoryStream(dense240, writable: false);
        SongModel song = Assert.IsType<SongModel>(warmupImporter.Import(denseStream, "Dense 240-Bar").Song);

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        clock.AdvanceMs(50.0);
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        Assert.Equal(240, score.Measures.Count);

        using var lazySheet = new SheetMusicRenderer { ShowNoteNames = true, IsDarkTheme = true };
        lazySheet.SetEngine(engine);
        lazySheet.NotifyScoreChanged(score);

        using SKSurface surface = PerformanceProbe.CreateOffscreenSurface(1280, 320);
        (double coldElapsedUs, _) = PerformanceProbe.RenderOnSurface(lazySheet.DrawFrame, surface, 1280, 320);
        SurfacePixelStats coldBar1Stats = PerformanceProbe.InspectSurfacePixels(surface);

        Assert.True(coldBar1Stats.HasNonUniformPixels);
        Assert.True(coldBar1Stats.NonZeroAlphaPixelCount > 100);
        Assert.True(
            coldElapsedUs < 20_000.0,
            $"Cold 1st-frame viewport-first SheetMusicRenderer render took {coldElapsedUs / 1000.0:F2} ms (budget < 20.0 ms).");

        // Wait for background SKPicture chunk workers to finish recording up to MaxRetainedChunks (48).
        await Task.Delay(350);
        Assert.InRange(lazySheet.RecordedChunkCountForTest, 1, SheetMusicRenderer.MaxRetainedChunks);

        // Bar 1 re-render after background completion must match cold bar 1 pixels cleanly.
        (double warmBar1Us, _) = PerformanceProbe.RenderOnSurface(lazySheet.DrawFrame, surface, 1280, 320);
        SurfacePixelStats settledBar1Stats = PerformanceProbe.InspectSurfacePixels(surface);
        Assert.True(warmBar1Us < 16_600.0, $"Settled bar 1 render took {warmBar1Us / 1000.0:F2} ms.");
        Assert.Equal(coldBar1Stats.PixelHash, settledBar1Stats.PixelHash);

        // Seek across distant measures (bars 60, 120, 180) and verify bounded lazy seek + 0-alloc steady-state + LRU cap <= 48 + parity.
        using var referenceSheet = new SheetMusicRenderer { ShowNoteNames = true, IsDarkTheme = true };
        referenceSheet.SetEngine(engine);
        referenceSheet.NotifyScoreChanged(score);
        _ = PerformanceProbe.RenderOnSurface(referenceSheet.DrawFrame, surface, 1280, 320);
        await Task.Delay(350);

        var barHashes = new HashSet<ulong>();
        foreach (int barIndex in new[] { 59, 119, 179 })
        {
            double targetMs = song.Bars[barIndex].StartTimeMs + 50.0;
            engine.SeekToMs(targetMs);
            engine.Update(clock.NowTicks);

            (double coldSeekUs, long coldSeekAllocBytes) = PerformanceProbe.RenderOnSurface(lazySheet.DrawFrame, surface, 1280, 320);
            SurfacePixelStats lazyBarStats = PerformanceProbe.InspectSurfacePixels(surface);
            Assert.True(lazyBarStats.HasNonUniformPixels, $"Scrolled bar {barIndex + 1} rendered uniformly/blank.");
            Assert.True(lazyBarStats.NonZeroAlphaPixelCount > 100, $"Scrolled bar {barIndex + 1} alpha count too low.");

            if (barIndex == 59)
            {
                // Chunk 29 is inside the initial 48-chunk background cache.
                Assert.True(
                    coldSeekUs < 5_000.0,
                    $"In-cache scrolled bar {barIndex + 1} took {coldSeekUs / 1000.0:F2} ms (expected < 5.0 ms).");
                Assert.True(
                    coldSeekAllocBytes <= 4096L,
                    $"In-cache scrolled bar {barIndex + 1} allocated {coldSeekAllocBytes} B (expected <= 4096 B).");
            }
            else
            {
                // Chunks 59 and 89 are outside the 48-chunk cache: cold seek records visible chunks cleanly, then steady-state settles to <= 4096 B.
                Assert.True(
                    coldSeekAllocBytes <= 32_768L,
                    $"Cold seek bar {barIndex + 1} allocated {coldSeekAllocBytes} B (expected <= 32768 B).");
            }

            Assert.True(
                lazySheet.RecordedChunkCountForTest <= SheetMusicRenderer.MaxRetainedChunks,
                $"Retained chunk count {lazySheet.RecordedChunkCountForTest} exceeded MaxRetainedChunks ({SheetMusicRenderer.MaxRetainedChunks}).");

            (double settledSeekUs, long settledSeekAllocBytes) = PerformanceProbe.RenderOnSurface(lazySheet.DrawFrame, surface, 1280, 320);
            SurfacePixelStats settledSeekStats = PerformanceProbe.InspectSurfacePixels(surface);
            Assert.Equal(lazyBarStats.PixelHash, settledSeekStats.PixelHash);
            Assert.True(
                settledSeekUs < 5_000.0,
                $"Steady-state scrolled bar {barIndex + 1} took {settledSeekUs / 1000.0:F2} ms (expected < 5.0 ms).");
            Assert.True(
                settledSeekAllocBytes <= 4096L,
                $"Steady-state scrolled bar {barIndex + 1} allocated {settledSeekAllocBytes} B (expected <= 4096 B).");

            barHashes.Add(lazyBarStats.PixelHash);

            _ = PerformanceProbe.RenderOnSurface(referenceSheet.DrawFrame, surface, 1280, 320);
            SurfacePixelStats refBarStats = PerformanceProbe.InspectSurfacePixels(surface);
            Assert.Equal(refBarStats.PixelHash, lazyBarStats.PixelHash);
        }

        Assert.Equal(3, barHashes.Count);
    }

    [Fact]
    public async Task T1_R3_03_MC3_AsyncSongLoadAndPreQuantization_RapidCancellationConvergesCleanly()
    {
        using var harness = new E2EAppHarness("t1_r3_03");
        LibrarySongItemViewModel songA = harness.ImportFixture("song_60.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(60, 16, 2), selectInLibrary: false);
        LibrarySongItemViewModel songB = harness.ImportFixture("song_80.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(80, 20, 2), selectInLibrary: false);
        LibrarySongItemViewModel songC = harness.ImportSample("c_major_scale.mid", selectInLibrary: false);

        // 1. Rapid selection hydration cancellation converges to songC.
        using var hydrateCts1 = new CancellationTokenSource();
        using var hydrateCts2 = new CancellationTokenSource();
        using var hydrateCts3 = new CancellationTokenSource();

        harness.ViewModel.Library.SelectedSong = songA;
        Task h1 = harness.ViewModel.Library.HydrateSelectedSongAsync(hydrateCts1.Token);
        hydrateCts1.Cancel();

        harness.ViewModel.Library.SelectedSong = songB;
        Task h2 = harness.ViewModel.Library.HydrateSelectedSongAsync(hydrateCts2.Token);
        hydrateCts2.Cancel();

        harness.ViewModel.Library.SelectedSong = songC;
        await harness.ViewModel.Library.HydrateSelectedSongAsync(hydrateCts3.Token);
        await ObserveCancelledAsync(h1);
        await ObserveCancelledAsync(h2);
        Assert.Equal(songC.Id, harness.ViewModel.Library.SelectedSong?.Id);

        // 2. Rapid PracticeSongAsync switches in SplitView converge to songB (80 bars).
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);

        using var loadCts1 = new CancellationTokenSource();
        using var loadCts2 = new CancellationTokenSource();
        Task p1 = harness.ViewModel.Library.PracticeSongAsync(songA, loadCts1.Token);
        loadCts1.Cancel();
        Task p2 = harness.ViewModel.Library.PracticeSongAsync(songB, loadCts2.Token);
        await p2;
        await ObserveCancelledAsync(p1);

        Assert.Equal(songB.Title, harness.Engine.CurrentSong?.Title);
        Assert.NotNull(harness.ViewModel.Practice.CurrentQuantizedScore);
        Assert.Equal(80, harness.ViewModel.Practice.CurrentQuantizedScore!.Measures.Count);

        // 3. Rapid quantization grid switches converge to Sixteenth without UI freeze or exceptions.
        int scoreChangedCount = 0;
        harness.ViewModel.Practice.ScoreChanged += _ => Interlocked.Increment(ref scoreChangedCount);

        QuantizationOption qQuarter = harness.ViewModel.Practice.AvailableQuantizations.First(q => q.Grid == QuantizationGrid.Quarter);
        QuantizationOption qEighth = harness.ViewModel.Practice.AvailableQuantizations.First(q => q.Grid == QuantizationGrid.Eighth);
        QuantizationOption qThirtySecond = harness.ViewModel.Practice.AvailableQuantizations.First(q => q.Grid == QuantizationGrid.ThirtySecond);
        QuantizationOption qSixteenth = harness.ViewModel.Practice.AvailableQuantizations.First(q => q.Grid == QuantizationGrid.Sixteenth);

        using var qCts1 = new CancellationTokenSource();
        using var qCts2 = new CancellationTokenSource();
        using var qCts3 = new CancellationTokenSource();
        using var qCts4 = new CancellationTokenSource();

        harness.ViewModel.Practice.SelectedQuantization = qQuarter;
        Task r1 = harness.ViewModel.Practice.RecomputeCurrentScoreAsync(qCts1.Token);
        qCts1.Cancel();

        harness.ViewModel.Practice.SelectedQuantization = qEighth;
        Task r2 = harness.ViewModel.Practice.RecomputeCurrentScoreAsync(qCts2.Token);
        qCts2.Cancel();

        harness.ViewModel.Practice.SelectedQuantization = qThirtySecond;
        Task r3 = harness.ViewModel.Practice.RecomputeCurrentScoreAsync(qCts3.Token);
        qCts3.Cancel();

        harness.ViewModel.Practice.SelectedQuantization = qSixteenth;
        await harness.ViewModel.Practice.RecomputeCurrentScoreAsync(qCts4.Token);
        await ObserveCancelledAsync(r1);
        await ObserveCancelledAsync(r2);
        await ObserveCancelledAsync(r3);

        QuantizedScore finalScore = Assert.IsType<QuantizedScore>(harness.ViewModel.Practice.CurrentQuantizedScore);
        Assert.Equal(QuantizationGrid.Sixteenth, finalScore.Grid);
        Assert.Equal(80, finalScore.Measures.Count);
        Assert.True(Volatile.Read(ref scoreChangedCount) >= 1);
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    public void T1_R3_04_MC4_ParallelLargeType1MultiTrackParsing_DeterministicParityAndThroughput()
    {
        var importer = new MidiFileImporter();
        // 4 tracks, 160 bars * 24 notes/bar = 3,840 notes = 7,680 NoteOn/NoteOff events (>= 4000 events, tracks >= 2).
        byte[] largeType1 = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 160, notesPerBar: 24, tracks: 4);

        SongModel first = ImportFromBytes(importer, largeType1, "LargeType1_A");
        SongModel second = ImportFromBytes(importer, largeType1, "LargeType1_B");

        Assert.Equal(1, first.MidiFormat);
        Assert.Equal(4, first.Tracks.Count);
        Assert.Equal(160 * 24, first.Notes.Count);
        Assert.Equal(160, first.Bars.Count);

        AssertSongParity(first, second);

        long prevTick = -1;
        for (int i = 0; i < first.Notes.Count; i++)
        {
            Assert.True(first.Notes[i].StartTick >= prevTick);
            prevTick = first.Notes[i].StartTick;
        }

        LatencyStats stats = PerformanceProbe.MeasureLatencyMicroseconds(
            warmupRuns: 2,
            sampleRuns: 8,
            () =>
            {
                using var ms = new MemoryStream(largeType1, writable: false);
                SongImportResult res = importer.Import(ms, "LargeType1_Throughput");
                Assert.True(res.IsSuccess, res.ErrorMessage);
            });
        Assert.True(
            stats.P95Us < 150_000.0,
            $"Parallel Type-1 4-track 3,840-note import p95={stats.P95Us / 1000.0:F2} ms exceeded 150 ms.");

        // Optional local Alicia.mid deterministic parity check when present on host.
        string aliciaPath = E2ERepoPaths.GetLocalVerificationFilePath(E2ERepoPaths.AliciaFileName);
        if (File.Exists(aliciaPath))
        {
            SongImportResult a1 = importer.Import(aliciaPath);
            SongImportResult a2 = importer.Import(aliciaPath);
            Assert.True(a1.IsSuccess, a1.ErrorMessage);
            Assert.True(a2.IsSuccess, a2.ErrorMessage);
            AssertSongParity(Assert.IsType<SongModel>(a1.Song), Assert.IsType<SongModel>(a2.Song));
        }
    }

    [Trait("Category", "PerformanceTarget")]
    [Fact]
    public async Task T1_R3_05_MC5_BackgroundAsyncPersistence_NonBlockingEnqueueAndCausalFlush()
    {
        using var tempDir = new IsolatedTempDir("t1_r3_05");
        string libraryDir = tempDir.GetPath("Library");
        string settingsDir = tempDir.GetPath("Settings");
        string historyDir = tempDir.GetPath("History");

        var settingsStore = new SettingsStore(settingsDir);
        var libraryService = new LibraryService(libraryDir);
        var historyStore = new RunHistoryStore(historyDir, libraryService);

        string samplePath = E2ERepoPaths.GetSamplePath("simple_two_hands.mid");
        SongImportResult imported = libraryService.ImportFile(samplePath);
        Assert.True(imported.IsSuccess, imported.ErrorMessage);
        SongModel song = Assert.IsType<SongModel>(imported.Song);
        libraryService.Flush();

        // 1. SettingsStore EnqueueSave + EnqueueUpdate + causal LoadAsync + FlushAsync
        var baseSettings = new AppSettings { SplitPoint = 55, FallSpeed = 1.5, ShowNoteNames = false };
        settingsStore.EnqueueSave(baseSettings);
        settingsStore.EnqueueUpdate(s => s with { SplitPoint = 64, LatencyOffsetMs = 14.5 });

        AppSettings causalSettings = await settingsStore.LoadAsync();
        Assert.Equal(64, causalSettings.SplitPoint);
        Assert.Equal(14.5, causalSettings.LatencyOffsetMs, 2);

        await settingsStore.FlushAsync();
        var reloadedSettingsStore = new SettingsStore(settingsDir);
        AppSettings diskSettings = reloadedSettingsStore.Load();
        Assert.Equal(64, diskSettings.SplitPoint);
        Assert.Equal(14.5, diskSettings.LatencyOffsetMs, 2);
        Assert.Empty(Directory.GetFiles(settingsDir, "*.tmp"));

        // 2. RunHistoryStore.EnqueueRecordRun + linked LibraryService stats update + causal read-after-write
        var run1 = new PracticeRunResult(
            Id: "mc5-run-1",
            SongId: song.Id,
            SongTitle: song.Title,
            CompletedUtc: new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc),
            Mode: PracticeMode.PlayAlong,
            Hand: PracticeHand.Both,
            IsLoop: false,
            LoopStartBar: null,
            LoopEndBar: null,
            TempoPercent: 95,
            AccuracyPercent: 88.5,
            TotalExpectedNotes: song.Notes.Count,
            PerfectCount: song.Notes.Count - 2,
            GoodCount: 1,
            OkCount: 1,
            MissCount: 0,
            WrongNoteCount: 0,
            MaxCombo: song.Notes.Count,
            BarMistakeCounts: new Dictionary<int, int>());

        var enqueueSw = Stopwatch.StartNew();
        historyStore.EnqueueRecordRun(run1);
        enqueueSw.Stop();
        Assert.True(enqueueSw.Elapsed.TotalMilliseconds < 25.0, $"EnqueueRecordRun blocked for {enqueueSw.Elapsed.TotalMilliseconds:F1} ms.");

        IReadOnlyList<PracticeRunResult> causalRuns = await historyStore.GetAllAsync();
        Assert.Single(causalRuns);
        Assert.Equal("mc5-run-1", causalRuns[0].Id);

        await historyStore.FlushAsync();
        var reloadedHistory = new RunHistoryStore(historyDir);
        var reloadedLibrary = new LibraryService(libraryDir);
        Assert.Single(reloadedHistory.GetAll());
        LibraryEntry? entryAfterRun1 = reloadedLibrary.GetById(song.Id);
        Assert.NotNull(entryAfterRun1);
        Assert.Equal(88.5, entryAfterRun1!.BestScore!.Value, 2);
        Assert.NotNull(entryAfterRun1.LastPracticedUtc);
        Assert.Empty(Directory.GetFiles(historyDir, "*.tmp"));
        Assert.Empty(Directory.GetFiles(libraryDir, "*.tmp"));

        // 3. PracticeEngine.SetAsyncPersistence(true) + CompleteRun() + FlushPersistenceAsync()
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock, runHistoryStore: historyStore, libraryService: libraryService, asyncPersistence: false);
        engine.SetAsyncPersistence(true);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.Play();
        clock.AdvanceMs(200.0);
        engine.Update(clock.NowTicks);

        var completeSw = Stopwatch.StartNew();
        PracticeRunResult? run2 = engine.CompleteRun();
        completeSw.Stop();
        Assert.NotNull(run2);
        Assert.True(completeSw.Elapsed.TotalMilliseconds < 50.0, $"Async CompleteRun blocked for {completeSw.Elapsed.TotalMilliseconds:F1} ms.");

        await engine.FlushPersistenceAsync();
        Assert.Equal(2, new RunHistoryStore(historyDir).GetAll().Count);
        Assert.Empty(Directory.GetFiles(historyDir, "*.tmp"));
        Assert.Empty(Directory.GetFiles(libraryDir, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    public void T1_R3_06_P0_8_DecoupledStopwatchOutputScheduler_TimingUnderUiHitchAndFastWake()
    {
        // Part A: Positive control (deterministic FakePracticeClock + ProcessDueEvents + TryGetNextWakeTicks)
        var importer = new MidiFileImporter();
        using var sampleStream = File.OpenRead(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        SongModel sampleSong = Assert.IsType<SongModel>(importer.Import(sampleStream, "C Major Scale").Song);

        var fakeClock = new FakePracticeClock();
        var detOutput = new MockMidiOutput();
        detOutput.SetDevices("Test Synth");
        Assert.True(detOutput.Open(0, out _));
        int detBeats = 0;

        using (var detScheduler = new StopwatchOutputScheduler(
            fakeClock,
            detOutput,
            _ => detBeats++,
            lookaheadMs: 80.0,
            startBackgroundThread: false))
        {
            var detEngine = new PracticeEngine(fakeClock, midiOutput: detOutput);
            detEngine.LoadSong(sampleSong);
            detEngine.SetMode(PracticeMode.Listen);
            detEngine.SetCountInEnabled(false);
            detEngine.SetMetronomeEnabled(true);
            detEngine.SetOutputScheduler(detScheduler);
            detEngine.Play();

            Assert.True(detEngine.TryGetNextWakeTicks(fakeClock.NowTicks, out long nextWake));
            Assert.True(nextWake >= fakeClock.NowTicks);

            for (int step = 0; step < 60; step++)
            {
                detEngine.Update(fakeClock.NowTicks);
                detScheduler.ProcessDueEvents(fakeClock.NowTicks);
                fakeClock.AdvanceMs(20.0);
            }

            Assert.True(detOutput.NoteOns.Count > 0);
            Assert.True(detBeats > 0);
        }

        // Part B: Real StopwatchClock.Shared decoupled timing during simulated 50ms UI frame hitches.
        byte[] steadyMidi = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 4, notesPerBar: 8, tracks: 2);
        using var steadyStream = new MemoryStream(steadyMidi, writable: false);
        SongModel steadySong = Assert.IsType<SongModel>(importer.Import(steadyStream, "Steady Playback").Song);

        var liveOutput = new MockMidiOutput();
        liveOutput.SetDevices("Live Synth");
        Assert.True(liveOutput.Open(0, out _));

        var beatTimestamps = new List<long>();
        var beatSync = new object();

        using (var liveScheduler = new StopwatchOutputScheduler(
            StopwatchClock.Shared,
            liveOutput,
            _ =>
            {
                lock (beatSync)
                {
                    beatTimestamps.Add(Stopwatch.GetTimestamp());
                }
            },
            lookaheadMs: 140.0,
            startBackgroundThread: true,
            timerResolutionProvider: OperatingSystem.IsWindows()
                ? WinMmTimerResolutionProvider.Instance
                : NullTimerResolutionProvider.Instance))
        {
            var liveEngine = new PracticeEngine(StopwatchClock.Shared, midiOutput: liveOutput);
            liveEngine.LoadSong(steadySong);
            liveEngine.SetMode(PracticeMode.Listen);
            liveEngine.SetCountInEnabled(false);
            liveEngine.SetMetronomeEnabled(true);
            liveEngine.SetOutputScheduler(liveScheduler);

            liveEngine.Play();
            liveEngine.Update(StopwatchClock.Shared.NowTicks);

            // Simulate 14 consecutive ~50ms UI hitches (~700ms total); scheduler must still fire notes and beat 2 during hitches.
            int noteOnsDuringHitch = 0;
            for (int hitch = 0; hitch < 14; hitch++)
            {
                int beforeUpdateNotes = liveOutput.NoteOns.Count;
                Thread.Sleep(50);
                int afterSleepBeforeUpdateNotes = liveOutput.NoteOns.Count;
                if (afterSleepBeforeUpdateNotes > beforeUpdateNotes)
                {
                    noteOnsDuringHitch += afterSleepBeforeUpdateNotes - beforeUpdateNotes;
                }

                liveEngine.Update(StopwatchClock.Shared.NowTicks);
            }

            Assert.True(
                noteOnsDuringHitch > 0,
                "Expected StopwatchOutputScheduler to dispatch MIDI NoteOn events during 50 ms UI Update() stalls.");
            Assert.True(liveOutput.NoteOns.Count >= 4, $"Expected multiple NoteOn events, got {liveOutput.NoteOns.Count}.");

            long[] recordedBeats;
            lock (beatSync)
            {
                recordedBeats = [.. beatTimestamps];
            }

            Assert.True(recordedBeats.Length >= 2, $"Expected >= 2 metronome beats during 700ms playback, got {recordedBeats.Length}.");
            double intervalMs = (recordedBeats[1] - recordedBeats[0]) * (1000.0 / Stopwatch.Frequency);
            Assert.InRange(intervalMs, 470.0, 530.0);

            liveEngine.Stop();
        }

        // Part C: Fast idle MIDI wake via MainViewModel.WakeRequested
        using var wakeHarness = new E2EAppHarness("t1_r3_06_wake");
        wakeHarness.ImportSample("c_major_scale.mid");
        wakeHarness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        wakeHarness.ViewModel.Practice.CountInEnabled = false;
        wakeHarness.StepAndPump(200.0);
        Assert.False(wakeHarness.ViewModel.ShouldContinueRendering());

        int wakeSignals = 0;
        wakeHarness.ViewModel.WakeRequested += () => Interlocked.Increment(ref wakeSignals);
        wakeHarness.MockInput.EmitEvent(new MidiInputEvent(wakeHarness.Clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));

        Assert.True(Volatile.Read(ref wakeSignals) >= 1);
        Assert.True(wakeHarness.ViewModel.ShouldContinueRendering());
    }

    [Fact]
    public void T1_R3_07_P2_11_FallingNotesOutOfRangePitches_VisualIndicatorsAlignWithWaitTargets()
    {
        var importer = new MidiFileImporter();

        // Positive control: in-range pitches 21..108 render cleanly in Wait mode.
        using (var inRangeStream = new MemoryStream(MidiFixtureBuilder.BuildExtremeKeySignatureAndLedgerMidi(), writable: false))
        {
            SongModel inRangeSong = Assert.IsType<SongModel>(importer.Import(inRangeStream, "InRange").Song);
            var posClock = new FakePracticeClock();
            var posEngine = new PracticeEngine(posClock);
            posEngine.LoadSong(inRangeSong);
            posEngine.SetMode(PracticeMode.Wait);
            posEngine.SetCountInEnabled(false);
            posEngine.Play();
            posClock.AdvanceMs(5.0);
            posEngine.Update(posClock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, posEngine.Snapshot.State);
            Assert.True(posEngine.Snapshot.WaitTargetKeys[21]);
            Assert.True(posEngine.Snapshot.WaitTargetKeys[60]);
            Assert.True(posEngine.Snapshot.WaitTargetKeys[108]);

            using var posRenderer = new FallingNotesRenderer { ShowNoteNames = true, IsDarkTheme = true };
            posRenderer.SetEngine(posEngine);
            OffscreenRenderResult posRender = PerformanceProbe.RenderOffscreen(posRenderer.DrawFrame, 1280, 400);
            Assert.True(posRender.HasNonUniformPixels);
        }

        // Out-of-range Wait targets: pitches 12 (< 21), 60, and 120 (> 108) must produce visible left and right edge indicators.
        using var outStream = new MemoryStream(MidiFixtureBuilder.BuildOutOfRangePitchMidi(), writable: false);
        SongModel outSong = Assert.IsType<SongModel>(importer.Import(outStream, "OutOfRange").Song);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(outSong);
        engine.SetMode(PracticeMode.Wait);
        engine.SetCountInEnabled(false);
        engine.Play();

        for (int i = 0; i < 10 && engine.Snapshot.State != PracticeState.WaitingForChord; i++)
        {
            clock.AdvanceMs(5.0);
            engine.Update(clock.NowTicks);
        }

        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.True(engine.Snapshot.WaitTargetKeys[12]);
        Assert.True(engine.Snapshot.WaitTargetKeys[60]);
        Assert.True(engine.Snapshot.WaitTargetKeys[120]);

        using var falling = new FallingNotesRenderer { ShowNoteNames = true, IsDarkTheme = true };
        falling.SetEngine(engine);

        const int width = 1280;
        const int height = 400;
        using SKSurface waitSurface = PerformanceProbe.CreateOffscreenSurface(width, height);
        _ = PerformanceProbe.RenderOnSurface(falling.DrawFrame, waitSurface, width, height);
        byte[] waitingBytes = CopySurfaceBytes(waitSurface);

        // Satisfy the out-of-range + middle chord and advance past it so edge Wait indicators clear.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 12, 90, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 120, 90, MidiEventKind.NoteOn));
        clock.AdvanceMs(10.0);
        engine.Update(clock.NowTicks);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 12, 0, MidiEventKind.NoteOff));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 120, 0, MidiEventKind.NoteOff));
        clock.AdvanceMs(600.0);
        engine.Update(clock.NowTicks);

        Assert.False(engine.Snapshot.WaitTargetKeys[12]);
        Assert.False(engine.Snapshot.WaitTargetKeys[120]);

        using SKSurface clearedSurface = PerformanceProbe.CreateOffscreenSurface(width, height);
        _ = PerformanceProbe.RenderOnSurface(falling.DrawFrame, clearedSurface, width, height);
        byte[] clearedBytes = CopySurfaceBytes(clearedSurface);

        // For height=400, keyboardHeight = Clamp(400 * 0.22, 88, 140) = 88 -> hitLineY = 312.
        // Verify falling-note lane (y: 0..312) and keyboard edge pill band (y: 312..400) independently
        // so falling blocks cannot mask missing keyboard Wait edge indicators.
        const int hitLineY = 312;
        const int edgeBandWidth = 48;

        int fallingLeftDiff = CountDifferingPixelsInRegion(waitingBytes, clearedBytes, width, height, xStart: 0, xEnd: edgeBandWidth, yStart: 0, yEnd: hitLineY);
        int fallingRightDiff = CountDifferingPixelsInRegion(waitingBytes, clearedBytes, width, height, xStart: width - edgeBandWidth, xEnd: width, yStart: 0, yEnd: hitLineY);
        int keyboardLeftDiff = CountDifferingPixelsInRegion(waitingBytes, clearedBytes, width, height, xStart: 0, xEnd: edgeBandWidth, yStart: hitLineY, yEnd: height);
        int keyboardRightDiff = CountDifferingPixelsInRegion(waitingBytes, clearedBytes, width, height, xStart: width - edgeBandWidth, xEnd: width, yStart: hitLineY, yEnd: height);

        Assert.True(fallingLeftDiff > 20, $"Expected visible left-edge falling indicator for Wait pitch 12 (< 21), differing pixels={fallingLeftDiff}.");
        Assert.True(fallingRightDiff > 20, $"Expected visible right-edge falling indicator for Wait pitch 120 (> 108), differing pixels={fallingRightDiff}.");
        Assert.True(keyboardLeftDiff > 20, $"Expected visible left-edge keyboard Wait pill for pitch 12 (< 21), differing pixels={keyboardLeftDiff}.");
        Assert.True(keyboardRightDiff > 20, $"Expected visible right-edge keyboard Wait pill for pitch 120 (> 108), differing pixels={keyboardRightDiff}.");
    }

    private static SongModel ImportFromBytes(MidiFileImporter importer, byte[] bytes, string name)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        SongImportResult result = importer.Import(stream, name);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        return Assert.IsType<SongModel>(result.Song);
    }

    private static void AssertSongParity(SongModel a, SongModel b)
    {
        Assert.Equal(a.MidiFormat, b.MidiFormat);
        Assert.Equal(a.Ppqn, b.Ppqn);
        Assert.Equal(a.DurationMs, b.DurationMs, 6);
        Assert.Equal(a.Tracks.Count, b.Tracks.Count);
        for (int i = 0; i < a.Tracks.Count; i++)
        {
            Assert.Equal(a.Tracks[i], b.Tracks[i]);
        }

        Assert.Equal(a.TempoChanges.Count, b.TempoChanges.Count);
        for (int i = 0; i < a.TempoChanges.Count; i++)
        {
            Assert.Equal(a.TempoChanges[i], b.TempoChanges[i]);
        }

        Assert.Equal(a.TimeSignatures.Count, b.TimeSignatures.Count);
        for (int i = 0; i < a.TimeSignatures.Count; i++)
        {
            Assert.Equal(a.TimeSignatures[i], b.TimeSignatures[i]);
        }

        Assert.Equal(a.KeySignatures.Count, b.KeySignatures.Count);
        for (int i = 0; i < a.KeySignatures.Count; i++)
        {
            Assert.Equal(a.KeySignatures[i], b.KeySignatures[i]);
        }

        Assert.Equal(a.Bars.Count, b.Bars.Count);
        for (int i = 0; i < a.Bars.Count; i++)
        {
            Assert.Equal(a.Bars[i], b.Bars[i]);
        }

        Assert.Equal(a.Notes.Count, b.Notes.Count);
        for (int i = 0; i < a.Notes.Count; i++)
        {
            Assert.Equal(a.Notes[i].TrackIndex, b.Notes[i].TrackIndex);
            Assert.Equal(a.Notes[i].Channel, b.Notes[i].Channel);
            Assert.Equal(a.Notes[i].NoteNumber, b.Notes[i].NoteNumber);
            Assert.Equal(a.Notes[i].Velocity, b.Notes[i].Velocity);
            Assert.Equal(a.Notes[i].StartTick, b.Notes[i].StartTick);
            Assert.Equal(a.Notes[i].DurationTicks, b.Notes[i].DurationTicks);
            Assert.Equal(a.Notes[i].DefaultHand, b.Notes[i].DefaultHand);
        }
    }

    private static async Task ObserveCancelledAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
            // Expected cancellation path.
        }
    }

    private static byte[] CopySurfaceBytes(SKSurface surface)
    {
        using SKImage snapshot = surface.Snapshot();
        using SKPixmap pixmap = snapshot.PeekPixels();
        return pixmap.GetPixelSpan().ToArray();
    }

    private static int CountDifferingPixelsInRegion(
        byte[] a,
        byte[] b,
        int width,
        int height,
        int xStart,
        int xEnd,
        int yStart,
        int yEnd)
    {
        int xs = Math.Clamp(xStart, 0, width);
        int xe = Math.Clamp(xEnd, 0, width);
        int ys = Math.Clamp(yStart, 0, height);
        int ye = Math.Clamp(yEnd, 0, height);
        int stride = width * 4;
        int diff = 0;

        for (int y = ys; y < ye; y++)
        {
            int row = y * stride;
            for (int x = xs; x < xe; x++)
            {
                int offset = row + x * 4;
                if (a[offset] != b[offset]
                    || a[offset + 1] != b[offset + 1]
                    || a[offset + 2] != b[offset + 2]
                    || a[offset + 3] != b[offset + 3])
                {
                    diff++;
                }
            }
        }

        return diff;
    }
}
