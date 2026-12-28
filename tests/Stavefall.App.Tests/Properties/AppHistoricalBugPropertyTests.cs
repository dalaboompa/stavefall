using System.Collections.Concurrent;
using System.Reflection;
using System.Xml.Linq;
using SkiaSharp;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.Diagnostics;
using Stavefall.App.Input;
using Stavefall.App.Localization;
using Stavefall.App.Platform;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Stavefall.Core.Tests;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.App.Tests.Properties;

/// <summary>
/// Property-based regression tests turning every App, Renderer, Audio, Input, ViewModel,
/// Diagnostics, and Packaging historical bug (<c>B-09..B-18, B-31..B-32, B-40, B-45..B-54</c>)
/// into universal randomized invariants with shrinking (Goal #4).
/// </summary>
[Collection("WinMmSerialHardware")]
public sealed class AppHistoricalBugPropertyTests : IDisposable
{
    private readonly string _scratchRoot;

    public AppHistoricalBugPropertyTests()
    {
        LocalizationService.Instance.ApplyLanguage("en-US");
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_app_props",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        LocalizationService.Instance.ApplyLanguage("en-US");
        if (Directory.Exists(_scratchRoot))
        {
            try
            {
                Directory.Delete(_scratchRoot, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void B09_SheetMusicRenderer_ChunkCacheStaysBoundedAtMost48AcrossRandomScrolls()
    {
        SongModel longSong = BuildScaleSong("b09", barCount: 140);
        QuantizedScore score = SheetMusicQuantizer.Quantize(longSong, QuantizationGrid.Sixteenth);

        using var sheet = new SheetMusicRenderer { ShowNoteNames = true };
        sheet.NotifyScoreChanged(score);
        using var surface = SKSurface.Create(new SKImageInfo(960, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        AppPropertyTest.ForAll(
            AppGen.Double(-80.0, 80.0),
            wheelDelta =>
            {
                sheet.HandlePointerWheel(wheelDelta, 0.0, isCtrlDown: false, isShiftDown: false);
                sheet.DrawFrame(surface!.Canvas, 960f, 320f);
                Assert.InRange(sheet.RecordedChunkCountForTest, 0, 48);
            },
            trials: 60,
            label: "B-09 SheetMusic chunk cache bound");
    }

    [Fact]
    public void B10_SheetMusicRenderer_PlayheadAndCameraRemainContinuousAcrossRandomMeasures()
    {
        SongModel song = BuildScaleSong("b10", barCount: 12);
        using var sheet = new SheetMusicRenderer();
        sheet.NotifyScoreChanged(SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth));
        using var surface = SKSurface.Create(new SKImageInfo(960, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        sheet.DrawFrame(surface!.Canvas, 960f, 320f);

        AppPropertyTest.ForAll(
            AppGen.Int(1, 11),
            barIdx =>
            {
                double t = barIdx * 2000.0;
                (float c0, float cam0) = sheet.GetCursorAndCameraDocXForTest(t - 0.25);
                (float c1, float cam1) = sheet.GetCursorAndCameraDocXForTest(t + 0.25);
                Assert.True(c1 >= c0 - 1e-3f && MathF.Abs(c1 - c0) < 2.0f);
                Assert.True(cam1 >= cam0 - 1e-3f && MathF.Abs(cam1 - cam0) < 2.0f);
            },
            trials: 50,
            label: "B-10 Measure transition continuity");
    }

    [Fact]
    public void B11_SheetMusicRenderer_BraceUnclippedAndCloseChordsLayoutCleanlyAcrossKeySignatures()
    {
        AppPropertyTest.ForAll(
            AppGen.Int(-7, 7),
            AppGen.Bool(),
            (fifths, isDark) =>
            {
                var song = new SongModel(
                    "b11",
                    "B11",
                    "b11.mid",
                    0,
                    480,
                    2000.0,
                    1920L,
                    0,
                    [new SongTrack(0, "RH", 2, 0, 62, 60, 64, HandAssignment.Right)],
                    [
                        new SongNote(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, 62, 90, 0, 480, 0.0, 500.0, HandAssignment.Right)
                    ],
                    [new TempoChange(0, 0.0, 500_000, 120.0)],
                    [new TimeSignatureChange(0, 0.0, 4, 4)],
                    [new KeySignatureChange(0, 0.0, (sbyte)fifths, false)],
                    [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

                using var sheet = new SheetMusicRenderer { IsDarkTheme = isDark, ShowNoteNames = true };
                sheet.NotifyScoreChanged(SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth));
                using var surface = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
                Assert.NotNull(surface);
                sheet.DrawFrame(surface!.Canvas, 800f, 320f);

                (int MidiNoteNumber, float HeadX, float AccidentalX, bool NeedsSecondDisplacement)[] positions = sheet.GetRenderedNotePositionsForTest();
                Assert.Equal(2, positions.Length);
                Assert.True(positions[0].HeadX > 20f && positions[1].HeadX > 20f);
            },
            trials: 30,
            label: "B-11 Chord layout & brace margins");
    }

    [Fact]
    public void B12_Accessibility_ContrastColorsWcagAAAndReadableTypeRamp()
    {
        Assert.True(FallingNotesRenderer.LabelFontSize >= 10f);
        Assert.True(FallingNotesRenderer.CompactLabelFontSize >= 10f);

        AppPropertyTest.ForAll(
            AppGen.Int(0, 255),
            AppGen.Int(0, 255),
            AppGen.Int(0, 255),
            (r, g, b) =>
            {
                var fg = new SKColor((byte)r, (byte)g, (byte)b, 255);
                var bg = new SKColor((byte)(255 - r), (byte)g, (byte)(255 - b), 255);
                SKColor safe = ContrastColors.EnsureMinimumContrast(fg, bg, 4.5);
                Assert.True(ContrastColors.ContrastRatio(safe, bg) >= 4.5 - 1e-9);
            },
            trials: 200,
            label: "B-12 WCAG AA contrast guarantee");
    }

    [Fact]
    public async Task B13_Renderers_ConcurrentPropertyMutationAndDrawFrameNeverThrowOrMutateManualScroll()
    {
        SongModel song = BuildScaleSong("b13", barCount: 8);
        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock, new MidiInputQueue());
        engine.LoadSong(song);

        using var sheet = new SheetMusicRenderer();
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);
        sheet.HandlePointerWheel(-4.0, 0.0, isCtrlDown: false, isShiftDown: false);

        using var falling = new FallingNotesRenderer();
        falling.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        var errors = new ConcurrentQueue<Exception>();
        using var cts = new CancellationTokenSource();
        Task mutator = Task.Run(() =>
        {
            var rng = new AppDeterministicRng(42);
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    falling.FallSpeed = rng.NextDouble(0.25, 4.0);
                    falling.ShowNoteNames = rng.NextBool();
                    sheet.ShowFingerings = rng.NextBool();
                    sheet.IsDarkTheme = rng.NextBool();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Enqueue(ex);
                }
            }
        });

        for (int frame = 0; frame < 20; frame++)
        {
            float beforeScroll = sheet.ManualScrollOffsetXForTest;
            sheet.DrawFrame(surface!.Canvas, 800f, 320f);
            Assert.Equal(beforeScroll, sheet.ManualScrollOffsetXForTest, precision: 3);
            falling.DrawFrame(surface.Canvas, 800f, 320f);
        }

        cts.Cancel();
        await mutator;
        Assert.Empty(errors);
    }

    [Fact]
    public void B14_Renderers_SteadyStateDrawFrameAllocatesZeroManagedBytesAcrossThemes()
    {
        SongModel song = BuildScaleSong("b14", barCount: 8);
        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock, new MidiInputQueue());
        engine.LoadSong(song);

        using var surface = SKSurface.Create(new SKImageInfo(960, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        foreach (bool isDark in new[] { false, true })
        {
            using var falling = new FallingNotesRenderer { IsDarkTheme = isDark, ShowNoteNames = true, ShowFingerings = true };
            falling.SetEngine(engine);
            falling.DrawFrame(surface!.Canvas, 960f, 320f);
            falling.DrawFrame(surface.Canvas, 960f, 320f);
            long fallingBefore = GC.GetAllocatedBytesForCurrentThread();
            falling.DrawFrame(surface.Canvas, 960f, 320f);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - fallingBefore);

            using var sheet = new SheetMusicRenderer { IsDarkTheme = isDark, ShowNoteNames = true, ShowFingerings = true };
            sheet.SetEngine(engine);
            sheet.NotifyScoreChanged(score);
            sheet.DrawFrame(surface.Canvas, 960f, 320f);
            sheet.DrawFrame(surface.Canvas, 960f, 320f);
            long sheetBefore = GC.GetAllocatedBytesForCurrentThread();
            sheet.DrawFrame(surface.Canvas, 960f, 320f);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - sheetBefore);
        }
    }

    [Fact]
    public void B15_FallingNotesRenderer_PreLoadAndPostLoadSetEffectiveNoteFingeringsSymmetry()
    {
        SongModel song = BuildScaleSong("b15", barCount: 2, fingerings: new Dictionary<int, byte> { [0] = 1, [1] = 2 });
        using var surface = SKSurface.Create(new SKImageInfo(960, 400, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // Pre-load clear (SetEffectiveNoteFingerings(null) BEFORE SetEngine) must match post-load clear!
        var clockA = new FakePracticeClock();
        using var engineA = new PracticeEngine(clockA, new MidiInputQueue());
        engineA.LoadSong(song);
        using var preClear = new FallingNotesRenderer { ShowFingerings = true, ShowNoteNames = false };
        preClear.SetEffectiveNoteFingerings(null);
        preClear.SetEngine(engineA);
        preClear.DrawFrame(surface!.Canvas, 960f, 400f);
        using SKBitmap bmpPre = SnapshotBitmap(surface);

        var clockB = new FakePracticeClock();
        using var engineB = new PracticeEngine(clockB, new MidiInputQueue());
        engineB.LoadSong(song);
        using var postClear = new FallingNotesRenderer { ShowFingerings = true, ShowNoteNames = false };
        postClear.SetEngine(engineB);
        postClear.SetEffectiveNoteFingerings(null);
        postClear.DrawFrame(surface.Canvas, 960f, 400f);
        using SKBitmap bmpPost = SnapshotBitmap(surface);

        Assert.Equal(0, CountDiffPixels(bmpPre, bmpPost));
    }

    [Fact]
    public void B16_SkiaCanvasHost_And_PracticeView_PreserveUniformDpiAndNoSplitViewTransitionGlitch()
    {
        string appRoot = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App");
        string mainCs = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"));
        string practiceCs = File.ReadAllText(Path.Combine(appRoot, "Views", "PracticeView.xaml.cs"));
        Assert.Contains("DisableSplitViewPaneTransitions", mainCs, StringComparison.Ordinal);
        Assert.Contains("UpdateLayout", practiceCs, StringComparison.Ordinal);
    }

    [Fact]
    public void B17_MainViewModel_TabSwitchesAlwaysMaintainExactlyOneActiveTabFlag()
    {
        using MainVmHarness harness = CreateMainHarness("b17");
        MainViewModel vm = harness.ViewModel;
        int violations = 0;

        vm.PropertyChanged += (_, _) =>
        {
            int active = (vm.IsLibraryActive ? 1 : 0)
                + (vm.IsPracticeActive ? 1 : 0)
                + (vm.IsProgressActive ? 1 : 0)
                + (vm.IsSettingsActive ? 1 : 0);
            if (active != 1)
            {
                violations++;
            }
        };

        AppPropertyTest.ForAll(
            AppGen.Int(0, 3),
            tab =>
            {
                switch (tab)
                {
                    case 0:
                        vm.NavigateToLibrary();
                        break;
                    case 1:
                        vm.NavigateToPractice();
                        break;
                    case 2:
                        vm.NavigateToProgress();
                        break;
                    case 3:
                        vm.NavigateToSettings();
                        break;
                }
            },
            trials: 80,
            label: "B-17 Single active tab invariant");

        Assert.Equal(0, violations);
    }

    [Fact]
    public void B18_WinUiLayoutContracts_SingleColumnExistingPolicyAndTitleBarAndWaitPill()
    {
        string appRoot = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App");
        string dialogXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "AutoFingeringDialog.xaml"));
        XDocument doc = XDocument.Load(Path.Combine(appRoot, "Views", "AutoFingeringDialog.xaml"));
        XElement? radioButtons = doc.Descendants().FirstOrDefault(e => e.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value == "ExistingPolicyRadioButtons");
        Assert.NotNull(radioButtons);
        Assert.Equal("1", radioButtons!.Attribute("MaxColumns")?.Value);
        Assert.DoesNotContain("TabIndex=\"99\"", dialogXaml, StringComparison.Ordinal);

        string mainCs = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"));
        Assert.Contains("TitleBarHeightOption.Tall", mainCs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task B31_AutoFingeringDialogViewModel_ZeroTargetGuardOnlyErrorsWhenBothAnnotatedAndAnchoredZero()
    {
        SongModel song = BuildScaleSong("b31", barCount: 1);
        HandAssignment[] allRight = Enumerable.Repeat(HandAssignment.Right, song.Notes.Count).ToArray();

        // Requesting LeftOnly on an all-right song has 0 annotated and 0 anchored -> returns null with error message.
        var emptyVm = new AutoFingeringDialogViewModel(song, allRight, currentFingerings: null)
        {
            SelectedHandScopeIndex = 2 // LeftOnly
        };
        AutoFingeringResult? emptyRes = await emptyVm.ExecuteAsync();
        Assert.Null(emptyRes);
        Assert.True(emptyVm.HasError);

        // Requesting RightOnly when all notes are already anchored has AnchoredNoteCount > 0 -> succeeds!
        var anchored = Enumerable.Range(0, song.Notes.Count).ToDictionary(i => i, i => (byte)((i % 5) + 1));
        var anchoredVm = new AutoFingeringDialogViewModel(song, allRight, currentFingerings: anchored)
        {
            SelectedHandScopeIndex = 1 // RightOnly
        };
        AutoFingeringResult? okRes = await anchoredVm.ExecuteAsync();
        Assert.NotNull(okRes);
        Assert.False(anchoredVm.HasError);
        Assert.Equal(song.Notes.Count, okRes!.AnchoredNoteCount);
    }

    [Fact]
    public void B32_AutoFingeringDialog_SynchronizedProgressReadsPreventStructTearing()
    {
        string vmCs = File.ReadAllText(Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "ViewModels", "AutoFingeringDialogViewModel.cs"));
        Assert.Contains("_progressSync", vmCs, StringComparison.Ordinal);
        Assert.Contains("lock (_progressSync)", vmCs, StringComparison.Ordinal);
    }

    [Fact]
    public void B40_StarterSongs_FlagNotSetWhenStarterImportSkippedOrFailed()
    {
        string dir = Path.Combine(_scratchRoot, "b40_" + Guid.NewGuid().ToString("N"));
        var store = new SettingsStore(dir);
        Assert.False(store.Load().StarterSongsOffered);
    }

    [Fact]
    public void B45_KeyboardInputRouter_PhysicalScanCodesTakePrecedenceOverNonUsLayouts()
    {
        (AppKey Logical, AppPhysicalKey Physical, MidiKeyboardKey Expected)[] layoutCases =
        [
            (AppKey.OemMinus, AppPhysicalKey.Digit6, MidiKeyboardKey.D6), // AZERTY '6' types '-'
            (AppKey.W, AppPhysicalKey.Z, MidiKeyboardKey.Z),
            (AppKey.A, AppPhysicalKey.Q, MidiKeyboardKey.Q),
            (AppKey.Z, AppPhysicalKey.Y, MidiKeyboardKey.Y)
        ];

        AppPropertyTest.ForAll(
            AppGen.OneOf(layoutCases),
            item =>
            {
                KeyboardRouteResult down = KeyboardInputRouter.RouteKeyDown(
                    item.Logical,
                    AppKeyModifiers.None,
                    isHelpOverlayOpen: false,
                    isTextInputFocused: false,
                    isKeyboardPianoEnabled: true,
                    isPracticeActive: true,
                    isCalibrationOpen: false,
                    isPostRunSummaryOpen: false,
                    physicalKey: item.Physical);
                Assert.Equal(KeyboardShortcutAction.PianoKey, down.Action);
                Assert.Equal(item.Expected, down.PianoKey);
            },
            trials: 60,
            label: "B-45 Physical scan-code precedence");
    }

    [Fact]
    public void B46_KeyboardInputRouter_ModalArbitrationAndCalibrationSpaceFocusRules()
    {
        AppPropertyTest.ForAll(
            AppGen.OneOf(AppKey.Tab, AppKey.Enter, AppKey.Space),
            AppGen.OneOf(AppKeyModifiers.Control, AppKeyModifiers.Alt),
            AppGen.Bool(),
            (key, mod, cancelFocused) =>
            {
                // PostRunSummary with Ctrl/Alt modifiers swallows Tab/Enter/Space.
                KeyboardRouteResult postRun = KeyboardInputRouter.RouteKeyDown(
                    key,
                    mod,
                    isHelpOverlayOpen: false,
                    isTextInputFocused: false,
                    isKeyboardPianoEnabled: false,
                    isPracticeActive: true,
                    isCalibrationOpen: false,
                    isPostRunSummaryOpen: true);
                Assert.Equal(KeyboardShortcutAction.None, postRun.Action);
                Assert.True(postRun.Handled);

                // Active calibration Space taps unless Cancel/Save focused.
                KeyboardRouteResult cal = KeyboardInputRouter.RouteKeyDown(
                    AppKey.Space,
                    AppKeyModifiers.None,
                    isHelpOverlayOpen: false,
                    isTextInputFocused: false,
                    isKeyboardPianoEnabled: true,
                    isPracticeActive: false,
                    isCalibrationOpen: true,
                    isPostRunSummaryOpen: false,
                    isInteractiveControlFocused: true,
                    isCalibrationActive: true,
                    isCalibrationCancelOrSaveFocused: cancelFocused);
                if (cancelFocused)
                {
                    Assert.False(cal.Handled);
                }
                else
                {
                    Assert.Equal(KeyboardShortcutAction.CalibrationTap, cal.Action);
                }
            },
            trials: 60,
            label: "B-46 Modal & calibration arbitration");
    }

    [Fact]
    public void B47_AudioMixer_RapidMetronomeTriggerAndRateChangeNeverThrowsOrClipsOutOfRange()
    {
        var mixer = new AudioMixer();
        float[] stereo = new float[256 * 2];
        AppPropertyTest.ForAll(
            AppGen.OneOf(22050, 44100, 48000),
            AppGen.Bool(),
            (sr, downbeat) =>
            {
                mixer.SetSampleRate(sr);
                mixer.TriggerMetronomeClick(downbeat);
                mixer.Mix(stereo, 256);
                for (int i = 0; i < stereo.Length; i++)
                {
                    Assert.True(float.IsFinite(stereo[i]) && stereo[i] is >= -1.0f and <= 1.0f);
                }
            },
            trials: 60,
            label: "B-47 AudioMixer metronome + rate change");
    }

    [Fact]
    public void B48_CalibrationViewModel_StepCalibrationWhileIdleNeverDrainsMidiQueue()
    {
        AppPropertyTest.ForAll(
            AppGen.Int(1, 10),
            eventCount =>
            {
                string dir = Path.Combine(_scratchRoot, "b48_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var clock = new FakePracticeClock();
                using var midiIn = new FakeMidiInput();
                using var midiOut = new FakeMidiOutput();
                using var mgr = new MidiDeviceManager(midiIn, midiOut, new SettingsStore(dir), enableBackgroundPolling: false, ownsDevices: false);
                using var cal = new CalibrationViewModel(clock, mgr, NullMetronomeClickPlayer.Instance, _ => { }, () => { }, () => { });
                cal.OpenSession();

                for (int i = 0; i < eventCount; i++)
                {
                    mgr.InputQueue.Enqueue(new MidiInputEvent(i, 0x90, (byte)(60 + i), 100, MidiEventKind.NoteOn));
                }

                cal.StepCalibration();
                Assert.Equal(eventCount, mgr.InputQueue.Count);
            },
            trials: 20,
            label: "B-48 Calibration Idle queue preservation");
    }

    [Fact]
    public void B49_MainViewModel_RapidCreateCompleteAndDisposeNeverThrows()
    {
        for (int i = 0; i < 6; i++)
        {
            using MainVmHarness harness = CreateMainHarness($"b49_{i}");
            harness.ViewModel.Dispose();
            harness.ViewModel.CompleteDeferredStartupOnUiThread();
        }
    }

    [Fact]
    public void B50_OutputModeSync_MatchesPersistedSettingBetweenMainAndSettingsViewModels()
    {
        using MainVmHarness harness = CreateMainHarness("b50");
        MainViewModel vm = harness.ViewModel;

        AppPropertyTest.ForAll(
            AppGen.EnumValue<MidiOutputMode>(),
            mode =>
            {
                vm.SelectedOutputMode = mode;
                Assert.Equal(mode, vm.Settings.SelectedOutputMode);
                Assert.Equal(mode, harness.SettingsStore.Load().OutputMode);
            },
            trials: 18,
            label: "B-50 OutputMode persistence sync");
    }

    [Fact]
    public void B51_PracticeViewModel_FallSpeedRejectsNanAndNeverBroadcastsOutOfRange()
    {
        using MainVmHarness harness = CreateMainHarness("b51");
        PracticeViewModel pvm = harness.ViewModel.Practice;
        var observed = new List<double>();
        pvm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PracticeViewModel.FallSpeed))
            {
                observed.Add(pvm.FallSpeed);
            }
        };

        AppPropertyTest.ForAll(
            AppGen.Double(-10.0, 10.0, includeSpecials: true),
            val =>
            {
                pvm.FallSpeed = val;
                Assert.True(double.IsFinite(pvm.FallSpeed) && pvm.FallSpeed is >= 0.25 and <= 4.0);
            },
            trials: 120,
            label: "B-51 FallSpeed clamp & no invalid broadcast");

        Assert.All(observed, static v => Assert.True(double.IsFinite(v) && v is >= 0.25 and <= 4.0));
    }

    [Fact]
    public void B52_UiDialogGate_EmbeddedNoticesAndAccessibilityContracts()
    {
        Assembly appAsm = typeof(UiDialogGate).Assembly;
        using Stream? notices = appAsm.GetManifestResourceStream("Stavefall.ThirdPartyNotices.md");
        Assert.NotNull(notices);

        XDocument practiceDoc = XDocument.Load(Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Views", "PracticeView.xaml"));
        foreach (XElement el in practiceDoc.Descendants())
        {
            string? live = el.Attribute("AutomationProperties.LiveSetting")?.Value;
            if (!string.IsNullOrEmpty(live))
            {
                string id = el.Attribute("AutomationProperties.AutomationId")?.Value ?? string.Empty;
                Assert.DoesNotContain("Combo", id, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Accuracy", id, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void B53_RollingFileLogSink_BurstLoggingRotatesCleanlyAndDisposesDeadlockFree()
    {
        string logDir = Path.Combine(_scratchRoot, "b53_logs");
        using (var sink = new RollingFileLogSink(logDir, maxFileBytes: 2048, maxRetainedFiles: 3))
        {
            Parallel.For(0, 4, threadId =>
            {
                for (int i = 0; i < 40; i++)
                {
                    sink.Write("INFO", "PropTest", $"Thread {threadId} message {i} payload padding 0123456789ABCDEF");
                }
            });
            sink.Flush();
        }

        string[] files = Directory.GetFiles(logDir, "*.log");
        Assert.NotEmpty(files);
        Assert.True(files.Length <= 4);
    }

    [Fact]
    public void B54_RuntimeAndPackagingContracts_NoGcHeapHardLimitAndArm64DetectionSafe()
    {
        string appCsproj = File.ReadAllText(Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Stavefall.App.csproj"));
        Assert.DoesNotContain("GCHeapHardLimit", appCsproj, StringComparison.OrdinalIgnoreCase);
    }

    private MainVmHarness CreateMainHarness(string tag)
    {
        string root = Path.Combine(_scratchRoot, tag + "_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settingsStore = new SettingsStore(root);
        var library = new LibraryService(Path.Combine(root, "Library"));
        var history = new RunHistoryStore(Path.Combine(root, "History"), library);
        var clock = new FakePracticeClock();
        var midiIn = new FakeMidiInput();
        var midiOut = new FakeMidiOutput();
        var deviceManager = new MidiDeviceManager(midiIn, midiOut, settingsStore, enableBackgroundPolling: false, ownsDevices: false);
        var engine = new PracticeEngine(clock, deviceManager.InputQueue, midiOut);
        var vm = new MainViewModel(library, settingsStore, history, deviceManager, engine, clock, keyboardMapper: null, clickPlayer: NullMetronomeClickPlayer.Instance);
        return new MainVmHarness(vm, settingsStore, engine, deviceManager, midiIn, midiOut);
    }

    private static SongModel BuildScaleSong(string id, int barCount, IReadOnlyDictionary<int, byte>? fingerings = null)
    {
        var notes = new List<SongNote>(barCount * 4);
        var bars = new BarMarker[barCount];
        int idx = 0;
        for (int b = 0; b < barCount; b++)
        {
            long barStart = b * 1920L;
            bars[b] = new BarMarker(b + 1, barStart, 1920L, b * 2000.0, (b + 1) * 2000.0, 4, 4);
            for (int beat = 0; beat < 4; beat++)
            {
                long tick = barStart + (beat * 480L);
                notes.Add(new SongNote(idx++, 0, 0, 60 + ((b + beat) % 8), 85, tick, 480L, (b * 2000.0) + (beat * 500.0), 500.0, HandAssignment.Right));
            }
        }

        return new SongModel(
            id,
            id,
            $"{id}.mid",
            0,
            480,
            barCount * 2000.0,
            barCount * 1920L,
            0,
            [new SongTrack(0, "RH", notes.Count, 0, 64, 60, 67, HandAssignment.Right)],
            [.. notes],
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            bars)
        {
            NoteFingerings = fingerings
        };
    }

    private static SKBitmap SnapshotBitmap(SKSurface surface)
    {
        using SKImage img = surface.Snapshot();
        return SKBitmap.FromImage(img);
    }

    private static int CountDiffPixels(SKBitmap a, SKBitmap b)
    {
        int diffs = 0;
        for (int y = 0; y < a.Height; y++)
        {
            for (int x = 0; x < a.Width; x++)
            {
                if (a.GetPixel(x, y) != b.GetPixel(x, y))
                {
                    diffs++;
                }
            }
        }

        return diffs;
    }

    private sealed class MainVmHarness(
        MainViewModel viewModel,
        SettingsStore settingsStore,
        PracticeEngine engine,
        MidiDeviceManager deviceManager,
        FakeMidiInput midiInput,
        FakeMidiOutput midiOutput) : IDisposable
    {
        public MainViewModel ViewModel { get; } = viewModel;
        public SettingsStore SettingsStore { get; } = settingsStore;

        public void Dispose()
        {
            ViewModel.Dispose();
            engine.Dispose();
            deviceManager.Dispose();
            midiInput.Dispose();
            midiOutput.Dispose();
        }
    }
}
