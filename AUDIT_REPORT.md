# HandsFree Stage 1 Comprehensive Code Audit & Pre-Change Baseline Report

**Repository:** `c:\Users\zhaor\HandsFree`  
**Target Runtime:** `.NET 10.0.404` (`net10.0`), C# `latest`, Avalonia `11.3.12`, SkiaSharp, WinMM P/Invoke, `Melanchall.DryWetMidi.Nativeless` `8.0.3`  
**Audit Scope:** All **111** production files under `src/` (`56` `HandsFree.Core`, `8` `HandsFree.Midi`, `47` `HandsFree.App` incl. opt-in `BenchmarkHook.cs`) — zero source modifications during Stage 1 (M0)  
**Baseline Artifacts:**
- SLOC Baseline: `baselines/sloc_baseline.json`
- Public / Internal / AXAML / CLI Surface: `baselines/pre_change_api_surface.json`
- Multi-Run Benchmark Baselines (All 11 Suites): `baselines/pre_change_benchmarks/SUMMARY.md` (`summary.json`, `inproc_run_1..3.*`, `process_run_1..3.*`, `packaging_run_1.*`)

---

## 1. Executive Summary & Baseline Metrics

HandsFree is a well-structured Windows desktop piano-practice application with strong pre-existing real-time invariants (`0.00` idle FPS, `0.0 B/frame` steady-state Skia rendering and `PracticeEngine.Update`, `StopwatchOutputScheduler` sub-millisecond output jitter under 45 ms UI hitches, and `MC-1`..`MC-5` parallelization). However, the Stage 1 audit uncovered **58 defects (`BUG-01`..`BUG-58`)**—including a **live `>200 MB` Working Set failure (`BUG-11`)**—alongside major algorithmic/I/O bottlenecks (`DryWetMidi.MidiFile.Read` object graph allocation, `O(N)` full-file JSON rewrites, synchronous log flushes, and slider-drag UI stalls) and substantial structural duplication across Skia controls, ViewModels, Views, Storage, and MIDI device wrappers.

### 1.1 Verified Test Suite Baseline (Pre-Change, Release, `--no-build`)
| Suite | Passed | Failed | Skipped | Total | Notes |
|---|---:|---:|---:|---:|---|
| `HandsFree.Core.Tests` | **535** | 0 | 0 | **535** | Executed with `BypassSandbox: true` (`32 s`). |
| `HandsFree.E2E.Tests` | **243** | **1** | 0 | **244** | **`T4_09_PublishedApp_RealProcess_StartupIdleCpuAndMemory_Lifecycle` FAILED**: `Restart WorkingSet64=204.24 MB >= 200 MB`. Excluded read-only: `T3_R5_04` (`Category=Arm64Vm`) and `T3_R5_01` (runs `dotnet build` in repo). |

### 1.2 Verified Pre-Change SLOC Baseline & 50% Stage 2 Targets
Measured deterministically via `baselines/sloc_baseline.json` (`src/**/*.cs` and `src/**/*.axaml`, excluding `bin/`, `obj/`, `tests/`, `benchmarks/`):

| Scope | Files | Total Lines | Non-Blank (`nb`) | Non-Blank Non-Comment (`nbnc`) | 50% Stage 2 `nb` Target | 50% Stage 2 `nbnc` Target |
|---|---:|---:|---:|---:|---:|---:|
| `HandsFree.Core` (`.cs`, M1+M2) | 56 | 15,100 | **13,207** | **11,333** | <= 6,603 | <= 5,666 |
| `HandsFree.Midi` (`.cs`, M2) | 8 | 3,852 | **3,330** | **3,038** | <= 1,665 | <= 1,519 |
| `HandsFree.App` (excl. `BenchmarkHook.cs`) | 46 | 22,591 | **19,962** | **18,549** | <= 9,981 | <= 9,274 |
| **Primary Prod Subtotal (excl. `BenchmarkHook.cs`)** | **110** | **41,543** | **36,499** | **32,920** | **<= 18,249** | **<= 16,460** |
| — C# only (excl. `BenchmarkHook.cs`) | 98 | 38,264 | 33,395 | 29,923 | **<= 16,697** | <= 14,961 |
| — AXAML only | 12 | 3,279 | 3,104 | 2,997 | <= 1,552 | <= 1,498 |
| Opt-in `BenchmarkHook.cs` (`EnableBenchmarkHook=true` only) | 1 | 586 | 512 | 506 | **<= 256** | <= 253 |
| **Combined Prod Total (incl. `BenchmarkHook.cs`)** | **111** | **42,129** | **37,011** | **33,426** | **<= 18,505** | **<= 16,713** |

### 1.3 Benchmark Baseline Highlights (11 Suites, Release)
- **Startup (`startup`)**: Unmodified external warm **656.4 ms [652.3..667.1]**; cold wall **779.4 ms [767.0..783.5]**; warm `first_frame_ms` **516.6 ms [512.0..525.1]** (all `< 2000 ms`).
- **Idle (`idle`)**: `0.00` FPS (`0` frames) in both `idle_library` (`0.065% [0.033..0.081]` sys CPU) and `idle_practice` (`0.057% [0.049..0.106]` sys CPU).
- **Memory & Live Playback (`memory`, `live_playback`) — FAILING `< 200 MB` GATE**: `idle` WS = **204.42 MB [204.34..204.44]**, `dense_split_view` WS = **221.86 MB [221.04..222.28]**, `live_playback` peak WS = **245.15 MB [244.41..245.78]** (`under_200_mb = False` on all 3 runs) despite Managed Live Heap being only `6.77–13.19 MB`.
- **MIDI Pipeline (`midi`, `synthetic_dense_240bars`)**: Import = **3.441 ms [3.283..3.457]** (`1177.4 KB`), Split = **0.012 ms [0.012..0.012]** (`23.5 KB`), Q1/16 = **2.936 ms [2.920..2.966]** (`1021.9 KB`).
- **Render & Live Loop (`render`, `live_loop`)**: `PracticeEngine.Update` = **1.00 us [1.00..1.10]** (`0.0 B`); 720p SplitView Composite = **1230.5 us [1225.2..1335.2]** (`811.1 [747.1..814.2]` FPS max, `0.0 B/frame`).
- **Packaging (`packaging`)**: `win-x64` zip = **46.86 MB** (exe **52.04 MB**), `win-arm64` zip = **44.50 MB** (exe **50.33 MB**), both `< 80 MiB`, `R2R=True`, `native_parity=True`.

---

## 2. Complete Per-File Audit Inventory (All 111 Source Files)

Every `.cs` and `.axaml` file under `c:\Users\zhaor\HandsFree\src\` (excluding `bin/`, `obj/`) was audited line-by-line. Counts match `baselines/sloc_baseline.json` (`tot` = total lines, `nb` = non-blank, `nbnc` = non-blank non-comment).

### 2.1 `src/HandsFree.Core/` — 56 `.cs` Files (`tot=15,100`, `nb=13,207`, `nbnc=11,333`)

| # | File (relative to project) | Milestone | `tot` | `nb` | `nbnc` | Audit Status / Findings |
|---:|---|---|---:|---:|---:|---|
| 1 | `Diagnostics\AppLog.cs` | M1 | 95 | 86 | 45 | Clean (thread-safe `Volatile.Read/Write`, fail-safe `try/catch`). |
| 2 | `Engine\HandSplitter.cs` | M2 | 486 | 435 | 399 | Clean; preserves 128-bin pitch histogram median fast-path (`<=16` tracks). Minor dup w/ `MidiFileImporter`. |
| 3 | `Engine\MetronomeScheduler.cs` | M2 | 517 | 452 | 440 | `BUG-19` (`LoadSong:84` unguarded `bar.Denominator <= 0`); dup `FindTempoAtTick` / `FindBarAtSongMs`. |
| 4 | `Engine\NoteGrader.cs` | M2 | 957 | 846 | 724 | Clean core grading; minor `FindBarNumberForTick` dup; `RecordWrongNote` fallback uses `songTimeMs: 0.0`. |
| 5 | `Engine\PracticeEngine.cs` | M2 | 3,007 | 2,606 | 2,394 | `BUG-07` (`1451, 1564` unclamped Wait-mode delta); dup binary searches & 256-slot active/scheduled buffers. |
| 6 | `Engine\PracticeOutputScheduler.cs` | M2 | 847 | 754 | 665 | Clean (`StopwatchOutputScheduler` 1024-slot min-heap, `AboveNormal` worker, `SpinWait`, `t_inDispatchDepth`). |
| 7 | `Engine\PracticeRenderSnapshot.cs` | M2 | 505 | 398 | 327 | Clean (`0 B` steady-state, 16-bit channel masks, 128-slot `WrongNoteMarker` ring buffer). |
| 8 | `Engine\SectionLoop.cs` | M2 | 87 | 77 | 46 | Clean (`SectionLoop.Create` clamps & swaps inverted bar ranges). |
| 9 | `Engine\SpeedTrainer.cs` | M2 | 138 | 114 | 74 | Clean (`25%..100%` `+5%` per clean pass; `SyncCurrentTempo` clamps `[25, 150]`). |
| 10 | `Midi\IMidiDeviceIndexUpdatable.cs` | M1 | 15 | 14 | 5 | Clean public interface. |
| 11 | `Midi\IMidiInput.cs` | M1 | 42 | 35 | 11 | Clean public interface. |
| 12 | `Midi\IMidiOutput.cs` | M1 | 60 | 51 | 13 | Clean public interface. |
| 13 | `Midi\IMidiOutputStatusNotifier.cs` | M1 | 13 | 12 | 5 | Clean public interface. |
| 14 | `Midi\LatencyCalibrator.cs` | M1 | 437 | 376 | 299 | Clean (`_matchWindowMs = min(0.45*beat, 300ms)`, 80ms debounce, MAD outlier >=40ms). |
| 15 | `Midi\MidiConnectionState.cs` | M1 | 22 | 17 | 9 | Clean public enum. |
| 16 | `Midi\MidiDeviceInfo.cs` | M1 | 74 | 67 | 35 | Clean public record (`MatchesIdentity`, `MatchesFp10`, `MatchesRolandOrFp10`). |
| 17 | `Midi\MidiEventKind.cs` | M1 | 19 | 15 | 8 | Clean public enum. |
| 18 | `Midi\MidiFileImporter.cs` | M1 | 1,508 | 1,341 | 1,303 | `BUG-20` (`488` track-index assumption); `OPT-01` double-read + `DryWetMidi.MidiFile.Read` allocs; 3x builder dup. |
| 19 | `Midi\MidiImportLimits.cs` | M1 | 248 | 213 | 169 | Clean OOM guard (`MidiImportLimits`, `MidiStructurePrescanner`); merges into span SMF parser (`OPT-01`). |
| 20 | `Midi\MidiInputEvent.cs` | M1 | 182 | 152 | 83 | Clean (`TryFromRawMessage` filters `0xF0..0xFF` & idle CCs, normalizes `NoteOn(v=0)`). |
| 21 | `Midi\MidiInputQueue.cs` | M1 | 320 | 288 | 220 | Clean (`Lock`-protected 4096-slot ring buffer, atomic `DrainTo`, drops oldest on overflow). |
| 22 | `Midi\MidiOutputMode.cs` | M1 | 16 | 13 | 7 | Clean public enum. |
| 23 | `Models\BarMarker.cs` | M1 | 18 | 17 | 9 | Clean public record. |
| 24 | `Models\HandAssignment.cs` | M1 | 14 | 11 | 7 | Clean public enum. |
| 25 | `Models\KeySignatureChange.cs` | M1 | 12 | 11 | 6 | Clean public record. |
| 26 | `Models\LibraryEntry.cs` | M1 | 26 | 25 | 13 | Clean public record. |
| 27 | `Models\NoteGrade.cs` | M1 | 20 | 15 | 9 | Clean public enum. |
| 28 | `Models\PracticeHand.cs` | M1 | 14 | 11 | 7 | Clean public enum. |
| 29 | `Models\PracticeMode.cs` | M1 | 14 | 11 | 7 | Clean public enum. |
| 30 | `Models\PracticeRunResult.cs` | M1 | 75 | 70 | 41 | Clean public record (`GetTopMistakeBars`). |
| 31 | `Models\PracticeState.cs` | M1 | 23 | 17 | 10 | Clean public enum. |
| 32 | `Models\PracticeViewMode.cs` | M1 | 16 | 13 | 7 | Clean public enum. |
| 33 | `Models\SongImportResult.cs` | M1 | 27 | 25 | 12 | Clean public record. |
| 34 | `Models\SongModel.cs` | M1 | 256 | 222 | 192 | `BUG-23` (`TickToTimeMs:200-204` negative ms if single `TempoChange.Tick > 0`); preserves `*Span` accessors. |
| 35 | `Models\SongNote.cs` | M1 | 31 | 29 | 16 | Clean public record. |
| 36 | `Models\SongTrack.cs` | M1 | 20 | 19 | 10 | Clean public record. |
| 37 | `Models\TempoChange.cs` | M1 | 12 | 11 | 6 | Clean public record. |
| 38 | `Models\TimeSignatureChange.cs` | M1 | 12 | 11 | 6 | Clean public record. |
| 39 | `Notation\NotationEnums.cs` | M1 | 67 | 53 | 27 | Clean public enums (`StaffKind`, `NoteDurationKind`, `AccidentalKind`, `StemDirection`). |
| 40 | `Notation\QuantizationGrid.cs` | M1 | 19 | 15 | 8 | Clean public enum. |
| 41 | `Notation\QuantizedBeamGroup.cs` | M1 | 16 | 15 | 7 | Clean public record. |
| 42 | `Notation\QuantizedChordEvent.cs` | M1 | 36 | 35 | 17 | Clean public record. |
| 43 | `Notation\QuantizedMeasure.cs` | M1 | 43 | 42 | 20 | Clean public record. |
| 44 | `Notation\QuantizedNotehead.cs` | M1 | 27 | 25 | 9 | Clean public record. |
| 45 | `Notation\QuantizedScore.cs` | M1 | 93 | 83 | 58 | Clean (`FindMeasureIndexAtSongMs`, `GetMeasureFractionAtSongMs`). |
| 46 | `Notation\SheetMusicQuantizer.cs` | M1 | 1,302 | 1,147 | 1,099 | `BUG-08` (`717-737,859`), `BUG-17` (`225` `rawSlots` int overflow), `BUG-18` (`790-797,858`); `OPT-03` linear lookup. |
| 47 | `Practice\ITimerResolutionProvider.cs` | M1 | 44 | 38 | 20 | Clean (`ITimerResolutionProvider`, `NullTimerResolutionProvider`). |
| 48 | `Storage\AtomicFileHelper.cs` | M1 | 253 | 227 | 176 | `BUG-14` part (`204` ms-resolution overwrite); sync `Thread.Sleep` retries up to 500-580 ms. |
| 49 | `Storage\HandsFreeJsonContext.cs` | M1 | 358 | 329 | 325 | `BUG-03` (`128,143,148` `!` null suppression; `235-294` missing `Enum.IsDefined`); verbose switch. |
| 50 | `Storage\LibraryService.cs` | M1 | 787 | 687 | 568 | `BUG-02` (`697-712` asymmetric corrupt recovery), `BUG-15` (`718-729` `IsValidEntry`); `OPT-02` `O(N)` JSON rewrite. |
| 51 | `Storage\RunHistoryStore.cs` | M1 | 740 | 657 | 556 | `BUG-01` (`81,140,350-384`), `BUG-14` (`644-659`), `BUG-16` (`555-583`); `OPT-02` `O(N)` JSON rewrite. |
| 52 | `Storage\SettingsStore.cs` | M1 | 471 | 401 | 285 | Clean (`LoadForUpdateCore` lock guard, `Normalize()` clamps/validates all fields). |
| 53 | `Storage\StoragePathCoordinator.cs` | M1 | 562 | 492 | 466 | `BUG-04` (`140-164` re-entrant `ExecuteSync` deadlock); preserves `StoragePathTable` & FIFO channel. |
| 54 | `Storage\StoragePathResolver.cs` | M1 | 19 | 16 | 16 | Clean (`HANDSFREE_DATA_DIR` override resolution). |
| 55 | `Timing\IPracticeClock.cs` | M1 | 26 | 23 | 7 | Clean public interface. |
| 56 | `Timing\StopwatchClock.cs` | M1 | 52 | 42 | 30 | Clean (saturating `MillisecondsToTicks` with `TwoPow63`). |

### 2.2 `src/HandsFree.Midi/` — 8 `.cs` Files (`tot=3,852`, `nb=3,330`, `nbnc=3,038`)

| # | File (relative to project) | Milestone | `tot` | `nb` | `nbnc` | Audit Status / Findings |
|---:|---|---|---:|---:|---:|---|
| 1 | `Devices\KeyboardMidiMapper.cs` | M2 | 534 | 472 | 363 | `BUG-21` (`115-126,380-427` overlapping keys premature `NoteOff`); 155-line `TryParseKeyName` switch. |
| 2 | `Devices\MidiBackendInfo.cs` | M2 | 10 | 9 | 5 | Clean public static class. |
| 3 | `Devices\MidiDeviceManager.cs` | M2 | 1,757 | 1,522 | 1,410 | `BUG-05` (`294-311,1473-1500` CTS race); `OPT-04`/`OPT-05` dup `O(N^2)` ordinals + CTS alloc. |
| 4 | `Devices\WinMmMidiInput.cs` | M2 | 591 | 508 | 483 | `BUG-06` (`348-496` disconnect scalar race), `BUG-22` (`174-219` callbacks under lock); `OPT-04` dup ordinal loop. |
| 5 | `Devices\WinMmMidiOutput.cs` | M2 | 592 | 511 | 491 | `BUG-22` minor (redundant `GetDevices()` under lock); `OPT-04` dup ordinal loop; preserves dirty-channel mask. |
| 6 | `Interop\ReentrantSpinGate.cs` | M2 | 88 | 77 | 72 | Clean re-entrant spin gate (`SpinWait` -> `Thread.Yield` -> `Thread.Sleep(1)`). |
| 7 | `Interop\WinMmInterop.cs` | M2 | 177 | 143 | 138 | Clean P/Invoke ABI (`MIDIINCAPSW`=76 B, `MIDIOUTCAPSW`=84 B, `midiInOpen` param 2 = `uint`). |
| 8 | `WinMmTimerResolutionProvider.cs` | M2 | 103 | 88 | 76 | Clean (`timeBeginPeriod`/`timeEndPeriod` with shutdown finalizer guard). |

### 2.3 `src/HandsFree.App/` — 47 Files (34 Prod `.cs` + 12 `.axaml` + 1 Opt-In `BenchmarkHook.cs`) (`tot=23,177`, `nb=20,474`, `nbnc=19,055`)

| # | File (relative to project) | Milestone | `tot` | `nb` | `nbnc` | Audit Status / Findings |
|---:|---|---|---:|---:|---:|---|
| 1 | `App.axaml` | M4 | 27 | 26 | 26 | Clean. |
| 2 | `App.axaml.cs` | M4 | 44 | 39 | 30 | `BUG-24 (APP-01)` (dead `BenchmarkHook.CreateMainViewModel()` mismatch). |
| 3 | `Audio\MetronomeAudioService.cs` | M4 | 231 | 204 | 167 | `BUG-56 (APP-33)` (`HasShutdownStarted` skips `PlaySoundW` stop before `GCHandle.Free()`), scattered P/Invoke. |
| 4 | `BenchmarkHook.cs` | M4 *(opt-in)* | 586 | 512 | 506 | Opt-in (`EnableBenchmarkHook=true` only). `BUG-24 (APP-01)`, `BUG-25 (APP-02)`, `BUG-26 (APP-03)`. |
| 5 | `Controls\AccuracyChartControl.cs` | M3 | 584 | 503 | 477 | `BUG-31 (APP-08)` (dead `_gridPaint`), duplicated `ICustomDrawOperation` & surface cache. |
| 6 | `Controls\FallingNotesControl.cs` | M3 | 2,340 | 2,041 | 1,959 | `BUG-11`, `BUG-31 (APP-08)`, `BUG-32 (APP-09)`, `BUG-33 (APP-10)`, `BUG-34 (APP-11)`, `BUG-35 (APP-12)`. |
| 7 | `Controls\FluentSkiaTypography.cs` | M3 | 61 | 50 | 44 | Clean (process-static `SharedUiTypeface` & `SharedBravuraTypeface`). |
| 8 | `Controls\SheetMusicControl.cs` | M3 | 3,256 | 2,892 | 2,799 | `BUG-11`, `BUG-13`, `BUG-36 (APP-13)`, `BUG-37 (APP-14)`, `BUG-38 (APP-15)`; `OPT-09` per-measure worker blob alloc. |
| 9 | `Controls\SkiaRenderCache.cs` | M3 | 265 | 235 | 231 | Clean (shared extraction target for M3). |
| 10 | `Controls\TopTimelineControl.cs` | M3 | 823 | 720 | 680 | `BUG-31 (APP-08)`, `BUG-32 (APP-09)`, `BUG-39 (APP-16)`. |
| 11 | `Diagnostics\AppDiagnostics.cs` | M4 | 171 | 148 | 113 | `BUG-57 (APP-34)` (`Shutdown` logs while holding `Sync` -> nested `_sync`). |
| 12 | `Diagnostics\AppLogTraceListener.cs` | M4 | 89 | 78 | 65 | Clean. |
| 13 | `Diagnostics\AppVersionInfo.cs` | M4 | 30 | 24 | 19 | Clean. |
| 14 | `Diagnostics\CrashReporter.cs` | M4 | 373 | 333 | 281 | `BUG-09` (3s+3s blocking `FlushAll()` inside `_sync` + double flush on `ReferenceEquals`). |
| 15 | `Diagnostics\RollingFileLogSink.cs` | M4 | 407 | 354 | 317 | `BUG-10` (sync `_writer.Flush()` per `Write()` under `_sync`), `BUG-58 (APP-35)` (`PruneOldFilesLocked` & `FileInfo.Length`). |
| 16 | `Input\KeyboardInputRouter.cs` | M4 | 452 | 379 | 310 | `BUG-53 (APP-30)` (missing `!hasCtrl && !hasAlt` on `isPostRunSummaryOpen`), dup `isHelpOverlayOpen` block. |
| 17 | `Input\TouchKeyboardService.cs` | M4 | 158 | 137 | 125 | `BUG-54 (APP-31)` (`ITipInvocation.Toggle` undocked OSK double-tap toggle caveat). |
| 18 | `Input\UiaAccessibilityHelper.cs` | M4 | 224 | 191 | 183 | Clean (`LastTouchReleaseArgs` weak-ref dedupe; minor visual tree scan). |
| 19 | `Input\UiaPeerCleanupHelper.cs` | M4 | 466 | 396 | 367 | `BUG-12` (13 private Avalonia reflection targets), `BUG-55 (APP-32)` (unlocked `s_nodes` enum + allocs). |
| 20 | `MainWindow.axaml` | M4 | 464 | 445 | 434 | `BUG-11`, `BUG-27 (APP-04)` (3 modal overlays eagerly instantiated then `UnloadContent`ed at startup). |
| 21 | `MainWindow.axaml.cs` | M4 | 1,582 | 1,393 | 1,366 | `BUG-11`, `BUG-27 (APP-04)`, `BUG-28 (APP-05)`, `BUG-29 (APP-06)`, `BUG-30 (APP-07)`. |
| 22 | `Program.cs` | M4 | 80 | 75 | 62 | `BUG-11` (`OPT-06`: `Win32RenderingMode.AngleEgl` loads ~40-55 MB ANGLE/D3D11/NVIDIA driver stack). |
| 23 | `Styles\Fluent2Controls.axaml` | M4 | 557 | 519 | 507 | Clean functionally; verbose selector/setter repetition (halving target). |
| 24 | `Styles\Fluent2Icons.axaml` | M4 | 35 | 32 | 28 | Clean. |
| 25 | `Styles\Fluent2Tokens.axaml` | M4 | 175 | 150 | 130 | Clean. |
| 26 | `ViewModels\BatchObservableCollection.cs` | M4 | 33 | 29 | 20 | Clean (`ReplaceAll` single-Reset notification). |
| 27 | `ViewModels\CalibrationViewModel.cs` | M4 | 570 | 497 | 420 | `BUG-40 (APP-17)` (`StepCalibration` drains/discards `InputQueue` when `CalibrationState.Idle`). |
| 28 | `ViewModels\LibraryViewModel.cs` | M4 | 883 | 765 | 656 | `BUG-43 (APP-20)`, `BUG-44 (APP-21)`, `BUG-45 (APP-22)` (`OPT-10` sync slider-drag JSON rewrite). |
| 29 | `ViewModels\MainViewModel.cs` | M4 | 1,538 | 1,333 | 1,199 | `BUG-42 (APP-19)` (`SelectedOutputMode` desync), `BUG-48 (APP-25)`, `BUG-49 (APP-26)`; redundant startup env branch. |
| 30 | `ViewModels\PostRunSummaryViewModel.cs` | M4 | 179 | 145 | 102 | Clean. |
| 31 | `ViewModels\PracticeViewModel.cs` | M4 | 1,211 | 1,040 | 928 | `BUG-46 (APP-23)`, `BUG-47 (APP-24)` (`NaN` check), `BUG-50 (APP-27)` (`PostClampedResyncIfUiActive`). |
| 32 | `ViewModels\ProgressViewModel.cs` | M4 | 579 | 494 | 426 | `BUG-41 (APP-18)` (`ResetLoadCts` `ObjectDisposedException`), unused `EnsureLoaded()`. |
| 33 | `ViewModels\SettingsViewModel.cs` | M4 | 832 | 722 | 649 | `BUG-42 (APP-19)` (double persist), `BUG-50 (APP-27)` (`PostClampedResyncIfUiActive` transient invalid state + 9x boilerplate). |
| 34 | `Views\CalibrationDialog.axaml` | M4 | 192 | 183 | 177 | Clean. |
| 35 | `Views\CalibrationDialog.axaml.cs` | M4 | 182 | 158 | 152 | `BUG-51 (APP-28)` (dup `InputPane` occlusion + `ConditionalWeakTable` closure lifecycle). |
| 36 | `Views\LibraryView.axaml` | M4 | 403 | 392 | 377 | Clean. |
| 37 | `Views\LibraryView.axaml.cs` | M4 | 230 | 205 | 197 | `BUG-52 (APP-29)` (`async void` post-await check missing + unsubscribed ctor handlers). |
| 38 | `Views\PostRunSummaryView.axaml` | M4 | 230 | 222 | 216 | Clean. |
| 39 | `Views\PostRunSummaryView.axaml.cs` | M4 | 18 | 16 | 9 | Clean. |
| 40 | `Views\PracticeView.axaml` | M4 | 419 | 406 | 393 | Clean. |
| 41 | `Views\PracticeView.axaml.cs` | M4 | 746 | 668 | 640 | `BUG-28 (APP-05)` (unsubscribed control events; 250-line dirty-signature field duplication). |
| 42 | `Views\ProgressView.axaml` | M4 | 218 | 206 | 201 | Clean. |
| 43 | `Views\ProgressView.axaml.cs` | M4 | 255 | 224 | 204 | `BUG-52 (APP-29)` (per-row `SizeChanged` handler & unsubscribed `TemplateApplied`/`SizeChanged`). |
| 44 | `Views\SettingsView.axaml` | M4 | 378 | 357 | 347 | Clean. |
| 45 | `Views\SettingsView.axaml.cs` | M4 | 267 | 235 | 226 | `BUG-51 (APP-28)` (dup `InputPane` occlusion + unsubscribed ctor handlers). |
| 46 | `Views\ShortcutsHelpOverlay.axaml` | M4 | 181 | 166 | 161 | 13 redundant `Grid.Row`/`Grid.Column` attributes inside `Border`s (`lines 63-136`). |
| 47 | `Views\ShortcutsHelpOverlay.axaml.cs` | M4 | 153 | 135 | 129 | `UpdateCardsLayout` scans `GetVisualDescendants()` on every resize (`line 109`). |

---

## 3. Complete Bug Catalog (`BUG-01`..`BUG-58`)

All 58 defects identified across Survey 2 (`BUG-01..13`), Core/Midi deep audit (`BUG-14..23`), and App deep audit (`BUG-24..58`, cross-referenced with Explorer 2 IDs `APP-01..35` in parentheses):

| ID | Location (`file:line`) | Severity | Category | Root Cause | Impact | Target |
|---|---|---|---|---|---|---|
| **BUG-01** | `src/HandsFree.Core/Storage/RunHistoryStore.cs:81,140,350-384` | **High** | State corruption / silent failure | `PersistRunCore` returns `true` even when disk persistence failed and the run was only buffered in `_pendingRuns` (lines 363, 382); callers gate `LibraryService.UpdatePracticeStats` on `persisted == true`. | If `runs.json` write fails and process exits before retry, `library.json` records `LastPracticedUtc` / `BestScore` for a run absent from `runs.json`. | **M1** |
| **BUG-02** | `src/HandsFree.Core/Storage/LibraryService.cs:697-712` | **Medium** | Data loss / inconsistency | In `TryLoadEntries`, when `hasCorruptEntries == true` and `validEntries.Count == 0`, it quarantines `library.json` and leaves no index file on disk, unlike `validEntries.Count > 0` which rewrites `validEntries`. | Asymmetric corrupt-file recovery state on disk depending on whether 0 or >=1 valid entries survived. | **M1** |
| **BUG-03** | `src/HandsFree.Core/Storage/HandsFreeJsonContext.cs:128,143,148,233-294` | **Medium** | Nullability bypass / enum validation | `ReadNullableString(ref reader)!` admits `null` into non-nullable `AppSettings` strings (`Theme`, `RightHandColor`, `LeftHandColor`) pre-`Normalize()`; `ReadOutputMode`/`ReadQuantizationGrid`/`ReadViewMode` cast `(EnumType)rawInt` without `Enum.IsDefined`. | `NullReferenceException` hazard pre-`Normalize()`; arbitrary invalid integer enum values survive JSON parse. | **M1** |
| **BUG-04** | `src/HandsFree.Core/Storage/StoragePathCoordinator.cs:140-164` | **High** | Deadlock hazard | `ExecuteSync` calls `Flush()` then loops `_execGate.Wait()` until `_pendingOrActiveCount == 0`. Any re-entrant `ExecuteSync` from inside a queued `work` delegate deadlocks permanently. | Hard process hang if any storage work item or downstream handler calls a synchronous store method on the same path. | **M1** |
| **BUG-05** | `src/HandsFree.Midi/Devices/MidiDeviceManager.cs:294-311,1473-1500` | **Medium** | Disposed-CTS token race | `NotifyDeviceChanged()` cancels and immediately disposes `_debounceCts` right after capturing `.Token`, passing a soon-disposed `CancellationToken` to `Task.Delay` (masked via `catch (ObjectDisposedException)`). | Brittle cancellation flow and per-burst CTS/Task allocations during rapid `WM_DEVICECHANGE` or concurrent `Dispose()`. | **M2** |
| **BUG-06** | `src/HandsFree.Midi/Devices/WinMmMidiInput.cs:348-358,412-428,455-496` | **Medium** | Race / lost disconnect state | Single scalar fields `_pendingDisconnectHandle`, `_pendingDisconnectEpoch`, and `_pendingDisconnectIsError` are overwritten on rapid `MIM_CLOSE`/`MIM_ERROR` across close/reopen cycles before ThreadPool drains them. | Stale or missed disconnect notifications under rapid USB MIDI hotplug thrashing. | **M2** |
| **BUG-07** | `src/HandsFree.Core/Engine/PracticeEngine.cs:1450-1451,1563-1564` | **Low** | Floating-point negative delta | Wait-mode chord-reach tick math `_clock.MillisecondsToTicks((chordAnchorMs - _anchorSongMs) / _tempoScale)` lacks `Math.Max(0.0, ...)` (unlike `SongMsToTicks:2741`). | Backward `_waitEnteredTicks` anchor drift on boundary Wait-mode resume frames when `_anchorSongMs > chordAnchorMs`. | **M2** |
| **BUG-08** | `src/HandsFree.Core/Notation/SheetMusicQuantizer.cs:717-737,859` | **Medium** | Model granularity mismatch | `IsTiedToNext` is stored at `QuantizedChordEvent` level (`true` if *any* note crosses barline), forcing `SheetMusicControl:3069-3087` to re-filter by `SongNoteIndex` + `MidiNoteNumber`. | Semantic coupling to UI workaround; API consumers reading `QuantizedChordEvent.IsTiedToNext` see false ties on shorter chord tones. | **M1** |
| **BUG-09** | `src/HandsFree.App/Diagnostics/CrashReporter.cs:114-125,148,343-364` | **High** | Crash-path blocking & double flush | `FlushAll()` blocks synchronously up to `3s` while holding `_sync`. When `Dispatcher.UIThread.UnhandledException` and `AppDomain.UnhandledException` fire for the same exception, `ReferenceEquals` calls `FlushAll()` a second time (up to `6s` total!). | Multi-second UI/process freeze on crash exit; single-pointer dedupe misses wrapped/interleaved exceptions. | **M4** |
| **BUG-10** | `src/HandsFree.App/Diagnostics/RollingFileLogSink.cs:100,124-125,250-256,300` | **High** | Thread contention under I/O stall | `Write()` opens `FileStream(..., FileOptions.None)` and calls synchronous `_writer.Flush()` on every log line while holding `_sync`. | AV or disk flush stalls block MIDI, UI, and worker threads calling `AppLog.Info`/`Warn`. | **M4** |
| **BUG-11** | `src/HandsFree.App/Program.cs:66`, `MainWindow.axaml*`, `SheetMusicControl.cs`, `FallingNotesControl.cs` | **Critical** | Memory budget breach (Test Fail) | Live `win-x64` process exceeds 200 MB Working Set (`T4_09` restart `204.24 MB`, `memory.idle` `204.42 MB`, `live_playback` `245.15 MB`). Driven by `Win32RenderingMode.AngleEgl` (~40-55 MB D3D11/ANGLE/NVIDIA stack), missing post-startup compaction, eager modals, and Skia/blob bloat. | Fails `T4_09` E2E test and `live_playback.under_200_mb` benchmark gate. | **M3, M4** |
| **BUG-12** | `src/HandsFree.App/Input/UiaPeerCleanupHelper.cs:23-56,391-458` | **Medium** | Reflection fragility | Relies on 13 private Avalonia 11.3.12 fields/nested types (`Control._automationPeer`, `UnrealizedSelectionPeer._owner`, `AutomationNode.s_nodes`, `AutomationPeer.ChildrenChanged`, `AutomationPeer.PropertyChanged`, etc.). | Silent UIA peer cleanup degradation on any Avalonia minor patch or trimming. | **M4** |
| **BUG-13** | `src/HandsFree.App/Controls/SheetMusicControl.cs:1468,1636-1643` | **Medium** | Background-thread Skia alloc | Background chunk workers pass `barNumBlobs: null`, forcing `RecordMeasureRangeCore` (`line 1638`) to allocate and dispose a temporary `SKTextBlob.Create` per measure on every chunk rebuild. | Unnecessary native Skia/HarfBuzz churn during SplitView chunk recording and zoom transitions. | **M3** |
| **BUG-14** | `src/HandsFree.Core/Storage/RunHistoryStore.cs:644-659` & `AtomicFileHelper.cs:204` | **Medium** | Data loss / quarantine overwrite | Asymmetric corrupt recovery leaves `runs.json` missing when `validRuns.Count == 0`; `TryQuarantineCorruptFile` names backups with `yyyyMMddHHmmssfff` and `overwrite: true`. | Asymmetric recovery state and potential `.corrupt.*.bak` overwrite within 1 ms. | **M1** |
| **BUG-15** | `src/HandsFree.Core/Storage/LibraryService.cs:718-729` | **Medium** | Missing deserialization validation | `IsValidEntry` omits checks for finite/non-negative `DurationMs`, `TrackCount`, `NoteCount`, `BestScore` `[0,100]`, `SplitPoint` `[0,127]`, and `Enum.IsDefined` on `TrackHandOverrides`. | Corrupt numeric/enum values survive load; `NaN`/`Infinity` causes `JsonSerializer.Serialize` to throw on subsequent save. | **M1** |
| **BUG-16** | `src/HandsFree.Core/Storage/RunHistoryStore.cs:555-583` | **Medium** | State divergence on delete | `RemoveRunsForSongCore` returns `0` on read lock without purging `_pendingRuns`, or purges `_pendingRuns` *before* `SaveRunsInternal` succeeds. | Deleted song's queued runs can reappear after unlock, or valid pending runs are lost if save throws `IOException`. | **M1** |
| **BUG-17** | `src/HandsFree.Core/Notation/SheetMusicQuantizer.cs:225` | **Medium** | Integer overflow | `(int)Math.Round(DurationTicks / ticksPerSlot)` overflows `(int)` on extreme `DurationTicks`, saturating to `int.MinValue` and clamping to `1` slot. | Extreme-duration MIDI notes wrap into 1-slot staccato noteheads instead of saturating safely. | **M1** |
| **BUG-18** | `src/HandsFree.Core/Notation/SheetMusicQuantizer.cs:790-797,858` | **Medium** | Tie-in granularity mismatch | `allTiedFromPrevious` is `false` whenever any notehead in a slot-0 chord is newly attacked, clearing `IsTiedFromPrevious` even if another pitch in the chord is tied across the barline. | Incoming barline tie is lost in the quantized model for mixed attack + sustain chords. | **M1** |
| **BUG-19** | `src/HandsFree.Core/Engine/MetronomeScheduler.cs:84` | **Low** | Divide-by-zero / Infinity | `double ticksPerBeat = (double)song.Ppqn * 4.0 / bar.Denominator;` does not guard `bar.Denominator <= 0` (unlike `PrepareCountIn:245`). | Manually constructed `SongModel` with invalid `Denominator <= 0` yields `Infinity`/`NaN` beat ticks. | **M2** |
| **BUG-20** | `src/HandsFree.Core/Midi/MidiFileImporter.cs:488` | **Low** | Track-index bounds assumption | `trackHands[n.TrackIndex]` assumes contiguous `0..N-1` track indices; `BuildTempoChanges`/`BuildTimeSignatures`/`BuildKeySignatures` duplicate sort+dedupe+walk 3x. | Refactor hazard during span SMF parser rewrite. | **M1** |
| **BUG-21** | `src/HandsFree.Midi/Devices/KeyboardMidiMapper.cs:115-126,380-427` | **Low** | Shared-pitch premature NoteOff | Overlapping lower-row (`Comma..Slash`) and upper-row (`Q..E`) keys map to identical MIDI pitches without per-pitch reference counting. | Releasing one overlapping key emits `NoteOff` while the other key is still held. | **M2** |
| **BUG-22** | `src/HandsFree.Midi/Devices/WinMmMidiInput.cs:174-219` & `WinMmMidiOutput.cs:163-220` | **Low** | Lock / callback ordering | `Open` invokes `GetDevices()` and `StateChanged` synchronously while holding `_lifecycleLock`. | Cross-thread contention stall if a `StateChanged` handler calls back into `Open`/`Close`/`Dispose`. | **M2** |
| **BUG-23** | `src/HandsFree.Core/Models/SongModel.cs:200-204` | **Low** | Negative time on non-zero first tempo | `TickToTimeMs` special-cases `tempoChanges.Length == 1` with `(tick - only.Tick) * ...`, returning negative ms when `0 < tick < only.Tick`. | Negative timestamp returned on manually constructed `SongModel` with first tempo at `Tick > 0`. | **M1** |
| **BUG-24 (APP-01)** | `src/HandsFree.App/BenchmarkHook.cs:76-97`; `App.axaml.cs:31` | **Low** | Dead code / signature mismatch | `BenchmarkHook.CreateMainViewModel()` is never called (`App.axaml.cs` calls `MainViewModel.CreateForDesktopStartup()`) and omits `deferStartupWork: true`. | Dead code drift risk in opt-in benchmark harness. | **M4** |
| **BUG-25 (APP-02)** | `src/HandsFree.App/BenchmarkHook.cs:432,443,461` | **Medium** | Unawaited async command | `RunMemoryScenarioAsync` calls `PracticeSongCommand.Execute(...)` without awaiting task completion (unlike `RunLivePlaybackScenarioAsync:285`). | Memory benchmark samples may capture before MIDI load/quantize completes. | **M4** |
| **BUG-26 (APP-03)** | `src/HandsFree.App/BenchmarkHook.cs:131,150-160` | **Low** | Missing error handling | `WriteStartupTelemetry` has no `try/catch` (unlike `WriteErrorTelemetry`). | Unhandled crash if benchmark telemetry file path is locked or read-only. | **M4** |
| **BUG-27 (APP-04)** | `src/HandsFree.App/MainWindow.axaml:448-462`; `MainWindow.axaml.cs:76-78,817-846` | **Medium** | Startup waste / tree theft | `MainWindow` eagerly instantiates 3 modal `UserControl`s, discards their `Content` at startup, then `EnsureContentLoaded` creates second instances and steals `Content`. | Wasted startup XAML parse/alloc and orphaned `ConditionalWeakTable`/event closures on discarded `RootGrid`s. | **M4** |
| **BUG-28 (APP-05)** | `src/HandsFree.App/MainWindow.axaml.cs:279-286`; `PracticeView.axaml.cs:96-100` | **Medium** | Resource / event leak | `MainWindow.OnClosed` leaves `PracticeWorkspace.DataContext` hooked to `MainViewModel.Practice` and calls `ReleaseOffscreenCaches()` instead of disposing Skia controls; `PracticeView` leaves ctor handlers attached. | Retained `SKFont`/`SKPaint`/`SKTextBlob` resources and event subscriptions if `OnDetachedFromVisualTree` does not fire on close. | **M4** |
| **BUG-29 (APP-06)** | `src/HandsFree.App/MainWindow.axaml.cs:478-490,810-814` | **Low** | Redundant compaction | Closing a modal calls `SyncOverlayLifecycle(host, false)` -> `PurgeSkiaAndCompactGc()`, then `HandleOverlayPropertyChanged` calls `PurgeSkiaAndCompactGc()` again. | Double Skia cache purge + GC pass on every modal close. | **M4** |
| **BUG-30 (APP-07)** | `src/HandsFree.App/MainWindow.axaml.cs:1396-1397` | **Low** | Missing NaN/Infinity guard | `PreClampDefaultFrameBeforeShow` casts `(int)Math.Round(Width * scale)` without checking `double.IsFinite(Width)`. | Overflow/invalid window sizing if `Width` is `NaN`. | **M4** |
| **BUG-31 (APP-08)** | `AccuracyChartControl.cs:56,406,538`; `TopTimelineControl.cs:65,688,781`; `FallingNotesControl.cs:146,153,2091,2098` | **Low** | Dead native allocs | 4 unused `SKPaint` fields (`_gridPaint`, `_tickPaint`, `_laneDividerPaint`, `_hitLinePaint`) are allocated and disposed but never drawn with. | Wasted native Skia objects per control lifecycle. | **M3** |
| **BUG-32 (APP-09)** | `FallingNotesControl.cs:960,400`; `TopTimelineControl.cs:473,169` | **Medium** | Render re-entrancy | `DrawFrameCore` calls `NotifySongChanged(song)` while holding `_drawSync`, invoking `InvalidateVisual()` from inside `Render`/`DrawFrame`. | Forces an extra redundant Avalonia invalidation/render pass on song switch. | **M3** |
| **BUG-33 (APP-10)** | `FallingNotesControl.cs:2112-2118` | **Medium** | Native Skia bloat | Eagerly creates `4 x 128 = 512` `SKTextBlob`s in `EnsureResources`, including out-of-range pitches `0..20`/`109..127` and non-white keys. | Unnecessary native memory/font pressure contributing to Working Set. | **M3** |
| **BUG-34 (APP-11)** | `FallingNotesControl.cs:212,235,258` | **Low** | Thread visibility gap | `ShowNoteNames`, `IsDarkTheme`, `IsKeyboardOnly` getters read fields without `_drawSync` while setters mutate them under `lock (_drawSync)`. | Stale reads on non-UI/render threads. | **M3** |
| **BUG-35 (APP-12)** | `FallingNotesControl.cs:67,884-929` | **Low** | Global class handler overhead | `IsVisibleProperty.Changed.AddClassHandler<Visual>` hooks every `Visual` in the process. | Scans touch control registry whenever any visual hides while touch input is active. | **M3** |
| **BUG-36 (APP-13)** | `SheetMusicControl.cs:1390-1531` | **Medium** | Native cache/context bloat | `ChunkCacheState` retains all `SKPicture` chunks (`120` for 240 bars) and spawns 2 `WorkerSkiaContext`s duplicating `SKFont`/paint/blob sets (must preserve `RecordedChunkCountForTest` semantics). | Elevated Working Set during SheetMusic and SplitView playback (`BUG-11`). | **M3** |
| **BUG-37 (APP-14)** | `SheetMusicControl.cs:467-538` | **High** | Data race | `IsDarkTheme`, `ShowNoteNames`, `RightHandHexColor`, `LeftHandHexColor`, and `SetEngine` mutate fields without `lock (_drawSync)`, racing with `DrawFrame` / `EnsureStaticPictures`. | Torn state or crashes during concurrent property changes and rendering. | **M3** |
| **BUG-38 (APP-15)** | `SheetMusicControl.cs:954` | **Low** | Render side-effect | `DrawFrameCore` clamps/mutates `_manualScrollOffsetX = scrollX - autoScrollX` inside `Render`. | Unexpected state mutation from read-only draw path. | **M3** |
| **BUG-39 (APP-16)** | `TopTimelineControl.cs:415-433,751-759` | **Low** | Event cleanup leak | `_touchHoldTimer.Tick` handler is never unsubscribed and `_touchHoldTimer` is never nulled on `Dispose()`. | Retained timer/control reference after dispose. | **M3** |
| **BUG-40 (APP-17)** | `ViewModels/CalibrationViewModel.cs:239-251` | **Medium** | Input loss | `StepCalibration()` drains `_deviceManager.InputQueue` into `_drainBuffer` *before* checking `if (_calibrator.State == CalibrationState.Idle) return;`. | Discards MIDI events while calibration dialog is open in Idle state. | **M4** |
| **BUG-41 (APP-18)** | `ViewModels/ProgressViewModel.cs:229-256,317-337,545-563` | **High** | CTS disposal race | `ResetLoadCts` calls `cts.Cancel(); cts.Dispose();` immediately; `SelectSongAsync` / `ApplyFilterAsync` `catch` blocks only handle `OperationCanceledException`, not `ObjectDisposedException`. | False error banners or unobserved task faults on rapid filter/song switches or `Dispose()`. | **M4** |
| **BUG-42 (APP-19)** | `ViewModels/SettingsViewModel.cs:457-466`; `MainViewModel.cs:1098-1107` | **Medium** | Double persist / state desync | `SettingsViewModel.OnSelectedOutputModeChanged` persists `OutputMode` twice; `MainViewModel.OnSelectedOutputModeChanged` fails to update `MainViewModel._settings`, leaving `Settings.SyncFromSettings(_settings)` stale. | Redundant disk write in Settings, and `OutputMode` desync when changed from Main toolbar. | **M4** |
| **BUG-43 (APP-20)** | `ViewModels/LibraryViewModel.cs:684-696,811-829` | **Medium** | CTS disposal race | `ResetHydrationCts` disposes `_hydrationCts` immediately; `HydrateSelectedSongAsync` catches `Exception` (incl. `ObjectDisposedException`) and displays a spurious error banner. | Spurious `'Cannot access a disposed object'` banner during rapid selection changes. | **M4** |
| **BUG-44 (APP-21)** | `ViewModels/LibraryViewModel.cs:557-624` | **High** | Async race | `PracticeSongAsync` (`UseAsyncBackgroundWork == true`) has no cancellation or version check. | Double-clicking two songs lets the slower import overwrite `PracticeRequested` after the newer selection. | **M4** |
| **BUG-45 (APP-22)** | `ViewModels/LibraryViewModel.cs:628-632,831-876` | **High** | UI thread stall | `ResetSplitPointToMiddleC` imports synchronously on UI thread; `OnSplitPointChanged` runs synchronous `O(N)` `LibraryService.UpdateHandPreferences` + `GetById` + `QuantizeFromSpan` on every slider drag tick. | Severe UI lag and redundant full JSON rewrites while dragging the Split Point slider. | **M4** |
| **BUG-46 (APP-23)** | `ViewModels/PracticeViewModel.cs:1083,1098-1126,1159-1177` | **High** | Unobserved task crash | `ResetQuantizeCts` disposes `_quantizeCts` immediately; fire-and-forget `RecomputeCurrentScoreAsync` only catches `OperationCanceledException`. | `ObjectDisposedException` escapes as an `UnobservedTaskException`. | **M4** |
| **BUG-47 (APP-24)** | `ViewModels/PracticeViewModel.cs:867-875` | **Medium** | NaN validation bypass | `Math.Abs(1.0 - double.NaN) > 1e-6` is `false`, allowing `PracticeViewModel.FallSpeed == double.NaN` (unlike `SettingsViewModel.cs:598` `!double.IsFinite`). | `FallSpeed = NaN` corrupts falling-notes rendering calculations. | **M4** |
| **BUG-48 (APP-25)** | `ViewModels/MainViewModel.cs:334-352,1041` | **Medium** | Shutdown race | `RunInitialDeviceRefreshAsync` runs `_deviceManager.EnsureInitialDevicesRefreshed()` unawaited on ThreadPool while `MainViewModel.Dispose()` can dispose `_deviceManager` concurrently. | Potential `ObjectDisposedException` / race on quick app exit. | **M4** |
| **BUG-49 (APP-26)** | `MainWindow.axaml.cs:87`; `ViewModels/MainViewModel.cs:780-785` | **Low** | KeyUp swallowing | Tunnel `OnWindowKeyUp` returns `Calibration.IsActive` (`true`), swallowing `KeyUp(Space)` before focused calibration buttons see key release. | Focused button visual pressed state sticks on `Space` during calibration. | **M4** |
| **BUG-50 (APP-27)** | `ViewModels/SettingsViewModel.cs:480-749`; `PracticeViewModel.cs:945-1024` | **Medium** | Transient invalid broadcast | `PostClampedResyncIfUiActive` temporarily assigns the invalid value before re-assigning the clamped value. | Listeners on `PropertyChanged` observe transient out-of-range values. | **M4** |
| **BUG-51 (APP-28)** | `Views/CalibrationDialog.axaml.cs:17-129`; `SettingsView.axaml.cs:69-162` | **Low** | Duplication / closure leak | Duplicated `InputPane` occlusion tracking; `CalibrationDialog` ties `ConditionalWeakTable` closures to `CalibrationRootGrid` (orphaned by `EnsureContentLoaded` tree theft). | Duplicated code and orphaned closure lifetime. | **M4** |
| **BUG-52 (APP-29)** | `Views/LibraryView.axaml.cs:98-224`; `Views/ProgressView.axaml.cs:34-35,164` | **Medium** | Post-await / event leaks | `async void` `OnImportMidiClick`/`OnDrop` lack post-await visual attachment checks before `ImportFilesAsync`; `LibraryView`/`ProgressView` never unsubscribe ctor handlers or per-row `SizeChanged`. | Operation on detached view after dialog close and retained row handlers. | **M4** |
| **BUG-53 (APP-30)** | `Input/KeyboardInputRouter.cs:189` | **Low** | Missing modifier check | `isPostRunSummaryOpen` accepts `Tab`/`Enter`/`Space` even when `Ctrl`/`Alt` are held (unlike `isHelpOverlayOpen:144` and `isCalibrationOpen:159`). | Modified shortcuts like `Ctrl+Enter` trigger summary actions. | **M4** |
| **BUG-54 (APP-31)** | `Input/TouchKeyboardService.cs:45,70` | **Low** | OSK toggle caveat | `ITipInvocation.Toggle` toggles OSK; when Windows 11 OSK is floating/undocked (`OccludedRect.Height == 0`), repeated focus taps can toggle it off. | Undocked touch keyboard can hide unexpectedly on repeated tap. | **M4** |
| **BUG-55 (APP-32)** | `Input/UiaPeerCleanupHelper.cs:418-445` | **Medium** | Reflection race / allocs | `GetNodesSnapshot()` iterates `AutomationNode.s_nodes` without synchronization and allocates a `List` + boxes `KeyValuePair` entries on every overlay/tab unload. | Potential `InvalidOperationException` on concurrent dictionary mutation + GC churn. | **M4** |
| **BUG-56 (APP-33)** | `Audio/MetronomeAudioService.cs:135-161` | **Low** | Shutdown handle race | When `Environment.HasShutdownStarted` is true, `Dispose` skips `PlaySoundW(IntPtr.Zero, ...)` and immediately frees pinned `GCHandle`s. | Async `PlaySoundW` can read freed PCM memory during shutdown. | **M4** |
| **BUG-57 (APP-34)** | `Diagnostics/AppDiagnostics.cs:133-167` | **Low** | Lock ordering hazard | `AppDiagnostics.Shutdown` calls `AppLog.Info` (`line 141`) while holding `AppDiagnostics.Sync`, acquiring `RollingFileLogSink._sync` nested inside `Sync`. | Latent lock-order inversion risk. | **M4** |
| **BUG-58 (APP-35)** | `Diagnostics/RollingFileLogSink.cs:290,300-344` | **Low** | Stale metadata / lock stall | `ResolveTargetPathForDateLocked` reads `FileInfo.Length` without `Refresh()`; `PruneOldFilesLocked` scans directory and deletes files synchronously under `_sync`. | Stale file size rollovers and synchronous directory deletion stalls under log lock. | **M4** |

### 3.1 Deep-Dive Root Cause Analysis: `BUG-11` (>200 MB Working Set)

Live read-only profiling (`VirtualQueryEx` + `QueryWorkingSetEx` + `GetMappedFileNameW`) against the published `dist/HandsFree-win-x64.zip` `HandsFree.App.exe` under isolated `T4_09` environment settings (`HANDSFREE_DATA_DIR`, `LOCALAPPDATA`, `APPDATA`) revealed why Working Set breaches `200 MB` despite Managed Live Heap staying at only **`6.77–13.19 MB`**:

1. **Working Set Region Breakdown (Idle Library View, 3.5 s settled)**:
   - Cold data dir: `WorkingSet64 = 199.41 MB`, `PrivateMemorySize64 = 160.49 MB`; Restart reusing data dir: `198.04 MB` at 3.5 s settle (`204.24 MB` at `T4_09`'s `1.5 s` settle; `204.42 MB` median in `memory.idle`; `245.15 MB` peak in `live_playback`).
   - **`MEM_IMAGE` (`60.17 MB`)** — Top contributors include 7 GPU/ANGLE/D3D11 DLLs totaling **`~20.0 MB`**: `nvwgf2umx.dll` (`7.71 MB`), `HandsFree.App.exe` (`4.87 MB`), `nvgpucomp64.dll` (`3.99 MB`), `av_libGLESv2.dll` (`3.53 MB`), `libSkiaSharp.dll` (`3.12 MB`), `d3dcompiler_47.dll` (`1.88 MB`), `d3d11.dll` (`1.13 MB`), `dcomp.dll` (`1.06 MB`), `nvspcap64.dll` (`0.70 MB`).
   - **`MEM_MAPPED` (`61.93 MB`)** — `<anonymous/section>` (`58.17 MB`), `icudtl.dat` (`0.79 MB`), `locale.nls` (`0.71 MB`), font caches + `segoe*.ttf` (`0.84 MB`), and NVIDIA shader cache `fc52a93b679ec36b.nvph` (`0.24 MB`).
   - **`MEM_PRIVATE` (`77.54 MB`)** — Includes `~30+ MB` `PAGE_EXECUTE_READ` (`0x20`) single-file R2R/assembly pages + native ANGLE/Skia heaps, whereas Managed Live Heap is only `~7.5 MB`.
2. **Primary Causes**:
   - **`Win32RenderingMode.AngleEgl` (`Program.cs:66`)**: Adds **`~40–55 MB`** of non-GC Working Set (`20 MB` GPU/ANGLE/D3D11 DLLs + `~20–35 MB` D3D11 swapchain, shader cache, and GPU command buffers), pinning idle WS at `198.5–204.4 MB` with zero headroom. Meanwhile `MainWindow.axaml:12` already sets `TransparencyLevelHint="None"`, and `PackagingProbe` checks that `av_libglesv2.dll` is bundled, not that `AngleEgl` is used at runtime.
   - **Deferred Compaction & Eager Modal Trees (`MainWindow.axaml:448-462`, `MainWindow.axaml.cs:143,155-208`)**: `T4_09` samples at `1500 ms` right as `CompleteDeferredStartupOnUiThread()` finishes, and `RunDeferredCompactCallback()` never fires after startup settles. Three modal `UserControl`s are also eagerly constructed at startup only to be unloaded (`BUG-27 / APP-04`).
   - **`live_playback` Spike to `245.15 MB`**: Under `AngleEgl`, active `SplitView` uploads CPU-rendered `SKImage`s (`FallingNotesControl`, `TopTimelineControl`), `120` `SKPicture` chunks + `2` `WorkerSkiaContext`s (`SheetMusicControl`, `BUG-36`), and `512` eager `SKTextBlob`s (`FallingNotesControl`, `BUG-33`) into GPU/ANGLE surfaces.
3. **Stage 2 Resolution Plan (M3 + M4)**:
   - **M4 (`Program.cs:66`)**: Switch `Win32PlatformOptions.RenderingMode` to `[Win32RenderingMode.Software]` (retaining `av_libglesv2.dll` in the published bundle for `PackagingProbe` parity) and benchmark `live_playback` CPU% + `T4_09` WS (expected drop from `204–245 MB` to `~140–160 MB`).
   - **M4 (`MainWindow.axaml*`)**: Replace eager modal `<views:...>` overlays with empty `<ContentControl>` hosts (`BUG-27`) and trigger one coalesced `ScheduleDeferredCompact()` after `CompleteDeferredStartupOnUiThread()`.
   - **M3 (`Controls/`)**: Lazily allocate out-of-range/black-key `SKTextBlob`s (`BUG-33`), share a unified `SheetGlyphSet` between UI and background workers (`BUG-13`, `BUG-36`), and purge unlocked Skia caches when leaving Practice.

---

## 4. Performance Bottlenecks (100x Targets) & Existing Optimizations to Preserve

### 4.1 Identified Bottlenecks (`OPT-01`..`OPT-10`)
| ID | Location | Baseline Metric / Complexity | Root Cause | Stage 2 Optimization Design | Target |
|---|---|---|---|---|---|
| **OPT-01** | `MidiFileImporter.cs:161-189,683-874`, `MidiImportLimits.cs` | `synthetic_dense_240bars` Import = **`3.441 ms` / `1,177.4 KB`** | Double-pass byte copy (`ReadBoundedBytes` -> `MidiStructurePrescanner` -> `MemoryStream` -> `DryWetMidi.MidiFile.Read` allocating hundreds of thousands of `MidiEvent` objects). | Replace `DryWetMidi.MidiFile.Read` in `Core` with a **single-pass zero-alloc `ReadOnlySpan<byte>` SMF Type 0/1 parser** using `ArrayPool<byte>.Shared` for `CanSeek` streams, merging limit checks, VLQ decoding, running status, and `MC-4` `Parallel.For` across `MTrk` byte slices (`5–20x+` faster, `>85%` less alloc). | **M1** |
| **OPT-02** | `RunHistoryStore.cs:350-384,586-670`, `LibraryService.cs:135-178,518-628` | `O(N)` disk read + JSON parse + rewrite per query/mutation (`MC-5` flush `128.1 ms`) | Every `GetAll`/`GetById`/`GetBySong`/`GetBestScoreForSong`/`RecordRun`/`UpdatePracticeStats` reads, deserializes, re-serializes indented JSON, and replaces the entire file (with `Thread.Sleep` retry loops in `AtomicFileHelper`). | Maintain **authoritative in-memory indices** inside `StoragePathCoordinator` (making warm reads **`>100x` faster** with zero disk I/O or JSON parse), and coalesce queued `EnqueueRecordRun` writes / append-log compaction so batch writes are `O(1)` amortized instead of `O(N^2)`. | **M1** |
| **OPT-03** | `SheetMusicQuantizer.cs:24-36,542-581,983-1007` | `synthetic_dense_240bars` Q1/16 = **`2.936 ms` / `1,021.9 KB`** | `PickLargestStandardChunk` scans `StandardDurations32` linearly on every rest/chord segment; `ResolveBars` allocates `List<BarMarker>` + `.ToArray()`. | Replace `PickLargestStandardChunk` with an `O(1)` lookup table / `BitOperations.LeadingZeroCount`; pre-size/pool `ResolveBars` buffers. | **M1** |
| **OPT-04** | `MidiDeviceManager.cs:1562-1615`, `WinMmMidiInput.cs:128-139`, `WinMmMidiOutput.cs:103-114` | 3x `O(N^2)` device ordinal scan on every 2s poll tick | Identical quadratic `DuplicateOrdinal` loops implemented in 3 classes, allocating `AsReadOnly` wrappers on every poll. | Extract a single shared linear/pooled ordinal helper in `HandsFree.Core.Midi` and skip wrapper reallocation when device lists are unchanged. | **M2** |
| **OPT-05** | `MidiDeviceManager.cs:294-311` | Heap alloc per `WM_DEVICECHANGE` | Allocates a new `CancellationTokenSource` + `Task.Delay` state machine per hotplug burst (also causes `BUG-05`). | Replace with a single reusable `System.Threading.Timer` (`Change(_debounceDelay, Timeout.InfiniteTimeSpan)`). | **M2** |
| **OPT-06** | `Program.cs:66`, `MainWindow.axaml*` | `204.42 MB` idle / `245.15 MB` live WS | `Win32RenderingMode.AngleEgl` GPU/driver overhead (`~40-55 MB`) + eager modal trees (`BUG-11`, `BUG-27`). | Switch to `[Win32RenderingMode.Software]`, defer modal visual trees to `<ContentControl>` hosts, and run post-startup compact. | **M4** |
| **OPT-07** | `RollingFileLogSink.cs:124-125,300-344` | Sync disk flush per log line | Every `Write()` invokes synchronous `_writer.Flush()` under `_sync`; rollover runs `PruneOldFilesLocked` under `_sync` (`BUG-10`, `BUG-58`). | Batch/buffered flushes for `INFO`/`TRACE` and flush immediately only on `WARN`/`ERROR`/dispose/crash; prune safely without blocking callers. | **M4** |
| **OPT-08** | `CrashReporter.cs:114-125,343-364` | Up to `3s + 3s` UI/exit stall on crash | Synchronous `FlushAll()` inside `_sync` called twice on duplicate `ReferenceEquals` exception (`BUG-09`). | Deduplicate reliably and enforce a single bounded non-reentrant flush budget outside prolonged lock contention. | **M4** |
| **OPT-09** | `SheetMusicControl.cs:1468,1636-1643`, `FallingNotesControl.cs:2112-2118` | `34.02 ms` / `1,863.8 KB` cold 1st frame; 512 eager blobs | Background workers allocate temporary `SKTextBlob` per measure (`BUG-13`); `FallingNotesControl` creates `512` `SKTextBlob`s eagerly (`BUG-33`); `4` dead `SKPaint`s (`BUG-31`). | Share immutable `SheetGlyphSet` between UI and workers, lazily create out-of-range/black-key blobs, and delete dead `SKPaint` fields. | **M3** |
| **OPT-10** | `LibraryViewModel.cs:628-632,831-876` | UI thread stall per slider tick | `OnSplitPointChanged` performs synchronous `O(N)` `LibraryService` JSON rewrite + re-quantization on every slider tick (`BUG-45`). | Debounce/async-offload split-point persistence and quantization off the UI thread. | **M4** |

### 4.2 Existing Optimizations That MUST Be Preserved
| ID | Component | Preserved Optimization | Verification Guard |
|---|---|---|---|
| **PRES-01** | `PracticeEngine.cs`, `PracticeRenderSnapshot.cs` | Zero-per-frame-alloc `Update` (`0.0 B`), pre-allocated `_drainBuffer` (insertion sort), `_activeOutputNotes`, 16-bit channel masks, 128-slot `WrongNoteMarker` ring buffer, and event-driven `TryGetNextWakeTicks`. | `render` (`engine_update`), `SkiaZeroAllocTests` |
| **PRES-02** | `PracticeOutputScheduler.cs`, `WinMmTimerResolutionProvider.cs` | `StopwatchOutputScheduler` 1024-slot min-heap, `AboveNormal` thread, `WaitHandle.WaitOne` idle sleep, 3 ms `SpinWait`, `timeBeginPeriod(1)`, lock-free generation cancellation + `CancelPendingAndConsumeWatermarks`. | `output_jitter`, `PracticeOutputSchedulerTests` |
| **PRES-03** | `HandSplitter.cs` | 128-bin pitch histogram median fast path (`ArrayPool<int>` + `stackalloc` for `<= 16` contiguous tracks). | `midi` (`hand_split`), `HandSplitterTests` |
| **PRES-04** | `SheetMusicQuantizer.cs` | `[ThreadStatic]` `QuantizerScratch`, `ArrayPool` prefix-sum flat bucket scatter, stamped `_alteredStamp`, precomputed `BuildSpellingLut` / `KeyAltsLut`, `MC-3` async quantize. | `midi` (`quantize_*`), `multicore` (`mc3`), `SheetMusicQuantizerTests` |
| **PRES-05** | `MidiFileImporter.cs`, `SongModel.cs` | `MC-4` parallel Type-1 track parse, `ArrayPool<PendingNoteOn>` free-list, `ArrayPool<RawNote>`, `MidiImportLimits` OOM bounds, and `SongModel` `*Span` (`CollectionsMarshal.AsSpan`) accessors. | `midi`, `multicore` (`mc4`), `MidiImportLimitsTests` |
| **PRES-06** | `WinMmMidiInput.cs`, `WinMmMidiOutput.cs`, `MidiDeviceManager.cs`, `ReentrantSpinGate.cs` | Rooted callback delegate + immediate `Stopwatch` timestamping, 4096-slot `MidiInputQueue`, Dekker input-clear barrier (`ClearInputQueueWithBarrier`), dirty-channel-only `SendAllNotesOff`, zero-SyncBlock `ReentrantSpinGate`, FP-10 > Roland > saved priority. | `M1MidiReliabilityTests`, `MidiDeviceManagerTests`, `MidiInputQueueTests` |
| **PRES-07** | `StoragePathCoordinator.cs`, `AtomicFileHelper.cs` | `MC-5` single-writer FIFO `Channel<Func<Task>>`, `StoragePathTable` weak-reference pruning, `AsyncGate` zero-OS-handle lock, atomic temp-write + replace. | `multicore` (`mc5`), `StorageDurabilityTests` |
| **PRES-08** | `Controls/*.cs` | Zero-alloc steady-state `DrawFrame` (`0.0 B/frame`), 1px resize-thrash guards (`0` rebuilds), `MC-2` lazy+parallel `SKPicture` chunks (`RecordedChunkCountForTest`), process-static `FluentSkiaTypography` typefaces, `CanonicalStaffSpace = 9.5f`. | `render`, `resize_thrash`, `multicore` (`mc2`), `SkiaZeroAllocTests` |
| **PRES-09** | `MainWindow.axaml.cs`, `PracticeView.axaml.cs`, `MainViewModel.cs`, `MetronomeAudioService.cs`, `BatchObservableCollection.cs` | Idle-stop animation loop (`0.00` idle FPS), minimized lookahead timer, dirty-signature bitmask diffing (`PackKeyMasks`), coalesced `PurgeSkiaAndCompactGc`, deferred startup (`CreateForDesktopStartup` -> `CompleteDeferredStartupOnUiThread`), pinned PCM WAV buffers, single-Reset `ReplaceAll`, `128 MiB` `HeapHardLimit` + `ConserveMemory=9`. | `idle`, `startup`, `live_loop`, `packaging`, `MainViewModelStartupTests` |

---

## 5. Dead / Redundant Code & Concrete SLOC Halving Plan

A cross-file scan across `src/`, `tests/`, and `benchmarks/` confirmed **zero whole unused files** and **zero dead public/internal types** (`ProgressSongFilterItem` is XAML-bound in `ProgressView.axaml`). Therefore, achieving **>=50% reduction** on BOTH `non_blank` (`nb <= 18,249`) and `non_blank_non_comment` (`nbnc <= 16,460`), as well as C#-only (`<= 16,697 nb`) and `BenchmarkHook.cs` (`<= 256 nb`), comes from removing dead members/attributes and systematically consolidating duplicated infrastructure:

### 5.1 Dead Code & Duplicated Patterns Identified
1. **Dead Code**: 4 unused `SKPaint` fields (`AccuracyChartControl._gridPaint`, `TopTimelineControl._tickPaint`, `FallingNotesControl._laneDividerPaint` & `_hitLinePaint`); unused `BenchmarkHook.CreateMainViewModel()`; unused `ProgressViewModel.EnsureLoaded()`; 13 redundant `Grid.Row`/`Grid.Column` attributes inside `Border` elements in `ShortcutsHelpOverlay.axaml:63-136`; redundant `MainViewModel.CreateForDesktopStartup` env branch duplicating `StoragePathResolver`; `PracticeEngine.RecomputeActiveNoteMetadata()` 1-line wrapper; obsolete `MidiFileImporter.RawNoteComparer` / `MidiStructurePrescanner` once unified into the span SMF parser.
2. **Duplicated Binary Searches (9 copies)**: `SongModel.TickToTimeMs`, `MidiFileImporter.FindTempoSegmentIndex`, `QuantizedScore.FindMeasureIndexAtSongMs`, `MetronomeScheduler.FindBarAtSongMs` / `FindBeatIndexAtOrAfter` / `FindTempoAtTick`, `NoteGrader.FindBarNumberForTick`, `PracticeEngine.ResolveBarAtSongMs` / `FindFirstNoteIndexAtOrAfterMs`, and `FallingNotesControl.FindFirstBarIndex` / `FindFirstNoteIndexAtOrAfterMs` -> unify into 2–3 shared span binary-search helpers.
3. **Duplicated Storage & JSON Plumbing (~570 lines)**: `LibraryService` & `RunHistoryStore` duplicate `GetAll*`/`Flush*`/`TryLoad*` + quarantine pipelines (~350 lines) -> extract shared `JsonIndexStore<T>` helper; `HandsFreeJsonContext.cs:85-357` has 15 verbose `else if` branches and 3 identical `Read*Enum` methods (~220 lines) -> replace with generic `ReadEnum<TEnum>` + table-driven serialization.
4. **Duplicated MIDI & Engine Patterns (~500 lines)**: 3x `BuildTempoChanges`/`BuildTimeSignatures`/`BuildKeySignatures` (~240 lines); `PracticeEngine` `_activeOutputNotes` vs `_scheduledOutputNotes` 256-slot eviction/ref-count (~140 lines); `KeyboardMidiMapper.TryParseKeyName` 155-line `switch` -> 25-line table; 3x `GetDevices()` ordinal loops (~100 lines).
5. **Duplicated Skia Control Scaffolding (~750+ lines)**: 4 identical `ICustomDrawOperation` classes, duplicated pitch/note-name tables (`FallingNotesControl`, `SheetMusicControl`, `LibraryViewModel`, `SettingsViewModel`), duplicated `SkiaSurfaceCache` + 1px resize-thrash guard + `DisposeAndNull`, and 28-arg `RecordMeasureRangeCore` + dual `WorkerSkiaContext` in `SheetMusicControl`.
6. **Duplicated ViewModel, View & AXAML Boilerplate (~1,300+ structural lines)**: `CtsSlot` helper (`LibraryViewModel`, `PracticeViewModel`, `ProgressViewModel`), `ClampAndResync` helper (9x in `SettingsViewModel` & `PracticeViewModel`), `InputPaneOcclusionHelper` (`CalibrationDialog`, `SettingsView`), `Win32WindowHelper` (`MainWindow`), generic `SyncWorkspace<TView>`, `struct FrameSignature` replacing 250 lines of parallel fields in `PracticeView.axaml.cs`, `<ContentControl>` modal hosts, and factored Fluent style setters in `Fluent2Controls.axaml`.
7. **Verbose Multi-Line XML Docs (~3,276 C# `///` lines)**: `Directory.Build.props` enforces `GenerateDocumentationFile=true` + `TreatWarningsAsErrors=true` (CS1591 on public APIs). Collapsing multi-line `<summary>/<param>/<returns>/<remarks>` blocks into concise single-line `/// <summary>...</summary>` preserves 100% CS1591 compliance while saving ~2,000+ `nb` lines—and structural consolidation ensures >=50% reduction on **`nbnc` (`<= 16,460`)** as well!

### 5.2 Per-Milestone SLOC Halving Plan
| Milestone | Scope | Files | Baseline `nb` | Baseline `nbnc` | 50% `nb` Gate | Stage 2 Target `nb` | Stage 2 Target `nbnc` |
|---|---|---:|---:|---:|---:|---:|---:|
| **M1** | `HandsFree.Core` (non-Engine: `Models`, `Midi`, `Notation`, `Storage`, `Diagnostics`, `Timing`, `Practice`) | 48 | 7,525 | 6,264 | <= 3,762 | **<= 3,550** | **<= 3,020** |
| **M2** | `HandsFree.Core/Engine` (8) + `HandsFree.Midi` (8) | 16 | 9,012 | 8,107 | <= 4,506 | **<= 4,300** | **<= 3,850** |
| **M3** | `HandsFree.App/Controls` | 6 | 6,441 | 6,190 | <= 3,220 | **<= 3,150** | **<= 3,000** |
| **M4** | `HandsFree.App` (Shell, `ViewModels`, `Views`, `Styles`, `Input`, `Audio`, `Diagnostics`, excl. Hook) | 40 | 13,521 | 12,359 | <= 6,760 | **<= 6,650** | **<= 6,100** |
| **Total (No Hook)** | **All 110 Prod Files** (`C#`: `33,395 -> <=16,697`; `AXAML`: `3,104 -> <=1,552`) | **110** | **36,499** | **32,920** | **<= 18,249** | **<= 17,650** | **<= 15,970** |
| **Hook (M4)** | `src/HandsFree.App/BenchmarkHook.cs` (`EnableBenchmarkHook=true` only) | 1 | 512 | 506 | <= 256 | **<= 250** | **<= 245** |
| **Total (Incl. Hook)** | **All 111 Files** | **111** | **37,011** | **33,426** | **<= 18,505** | **<= 17,900** | **<= 16,215** |

---

## 6. Preserved User-Facing Features, Public APIs, CLI/Env-Vars, AXAML UIA Names, and `InternalsVisibleTo` Contracts

### 6.1 User-Facing Features (16 Feature Groups — 100% Parity Required)
1. **USB MIDI & Roland FP-10 Integration**: `FP-10` > `Roland` > saved device priority, 250 ms hotplug debounce, `PortBusy` detection + **Retry**, manual input/output device dropdowns.
2. **Output Modes (`Out:`)**: `PianoMidiOut`, `GsWavetableSynth` (with missing-synth `!` badge), `None`.
3. **PC Piano Fallback**: Auto-enables when no MIDI input connected, `PC Piano: ON/OFF`, 2-octave QWERTY (`Z..M , L . ; /`, `Q..P`), `PageUp`/`PageDown` octave shift (`-4..+6`), `\` CC64 sustain, on-screen touch/pointer 88-key piano (`A0–C8`) + `CC64 Sustain` badge.
4. **MIDI Library & Import**: File picker & drag-and-drop `.mid`/`.midi`, SMF 0/1, `MidiImportLimits` (2 MiB, 256 tracks, 250k events, 100k notes), channel-10 drum exclusion banner, `library.json` persistence, per-track hand overrides (`Right`/`Left`/`Ignored`), pitch split slider (`21–108`, default `C4=60`).
5. **Practice Modes & Transport**: `Listen`, `PlayAlong`, `Wait` (20 ms chord grouping), `Both`/`Right`/`Left` + `Auto-Play Other`, `Play`/`Pause`/`Restart`/`Stop`, `25%–150%` tempo (`5%` steps, no playhead jump), 1-bar count-in, metronome flash + MIDI/PC click, seekable `TopTimelineControl`.
6. **Section Loops & Speed Trainer**: `Shift+Drag` / right-drag / touch-hold timeline selection, toolbar bar inputs, `[` / `]` hotkeys, **Clear** loop; **Speed Trainer** (`Start` %, `Goal` %, `+5%` per clean pass up to `100%`).
7. **Grading, Post-Run Summary & Progress**: Latency-compensated grading (`Perfect`/`Good`/`OK`/`Miss`/`Wrong`), live `Combo` & `Acc %`, post-run overlay with top 5 `Bars With Most Mistakes`, `runs.json` history, **Progress** tab (song filter, KPIs, `AccuracyChartControl`, run table).
8. **Visualization & Sheet Music**: `Falling Notes`, `Sheet Music` (Bravura SMuFL grand staff, key/time signatures, stems/beams/flags, rests, barline ties, cursor, hit/miss/wrong indicators, zoom/pan), `Split View`, grids `1/4..1/32`, `Note Names`, `Fall Speed` (`0.25x–4.00x`).
9. **Settings, Calibration & Shortcuts**: `LatencyCalibrationDialog` (4 lead-in + 8 target beats, MAD outlier filter) + manual `-500..+500 ms`, grading windows, `System`/`Light`/`Dark` theme, custom hand hex colors + presets, **Reset to Defaults**, R5 shortcut arbitration (`Space`, `R`/`Ctrl+R`, `[`/`]`, `+`/`-`, `W`/`Ctrl+W`, `H`/`Ctrl+H`, `?`/`F1`, `Esc`), `ShortcutsHelpOverlay`.
10. **Touch, UIA, Diagnostics & Packaging**: `TouchKeyboardService` (`ITipInvocation`), `UiaAccessibilityHelper` + `UiaPeerCleanupHelper`, rolling file logs (`2 MiB`, 5 files), `CrashReporter` (10 crash logs), single-file R2R `win-x64` & `win-arm64` (`< 80 MiB`, no `BenchmarkHook`, no `DryWetMidi.Native`).

### 6.2 Public API Surface (`baselines/pre_change_api_surface.json`)
Full machine-verifiable public signatures (`public` types + `public`/`protected` members, incl. CommunityToolkit.Mvvm generated properties/commands) are recorded in `baselines/pre_change_api_surface.json` via `MetadataLoadContext`:
- **`HandsFree.Core`**: **67** `public` types; `InternalsVisibleTo`: `HandsFree.App, HandsFree.Benchmarks, HandsFree.Core.Tests`.
- **`HandsFree.Midi`**: **8** `public` types; `InternalsVisibleTo`: `HandsFree.Core.Tests`.
- **`HandsFree.App`**: **41** `public` types; `InternalsVisibleTo`: `HandsFree.Benchmarks, HandsFree.Core.Tests`.

### 6.3 CLI Entry Points & Runtime Environment Variables
- **App Entry Point**: `HandsFree.App.Program.Main(string[] args)` + `public static AppBuilder BuildAvaloniaApp()`.
- **Always-Active Env Var**: `HANDSFREE_DATA_DIR` (overrides `%LOCALAPPDATA%\HandsFree` in `StoragePathResolver`).
- **Opt-In Benchmark Env Vars (`-p:EnableBenchmarkHook=true` only)**: `HANDSFREE_BENCHMARK_STARTUP_EXIT`, `HANDSFREE_BENCHMARK_SCENARIO` (`idle_library`, `idle_practice`, `memory`, `live_playback`), `HANDSFREE_BENCHMARK_TELEMETRY_PATH`. Default Release and `dist/*.zip` builds MUST exclude `BenchmarkHook` (`Assert-NoBenchmarkHook`).
- **Benchmark Harness CLI (`HandsFree.Benchmarks`)**: `--output-json`, `--output-md`, `--exe`, `--compare`, `--suites`, `--help`/`-h`.

### 6.4 AXAML Identifiers & UIA Names (`baselines/pre_change_api_surface.json`)
Across all **12** `.axaml` files: **159** unique `x:Name`/`Name` attributes, **37** `AutomationProperties.Name` values, **96** `x:Key` resources, and **47** named style classes. All control `Name`s and `AutomationProperties.Name`s queried by `LiveProcessProbe`, `UiaAutomationProbe`, `HeadlessUiProbe`, `UiaAccessibilityHelper`, and `FindControl<T>` MUST be preserved verbatim.

### 6.5 `InternalsVisibleTo` Contracts (`baselines/pre_change_api_surface.json`)
- **`HandsFree.Core.Tests`**: **87** IL-referenced `internal` symbols across **11** internal types (`Core`: `HandSplitter.ComputeAssignments`, `MetronomeScheduler`, `PracticeRenderSnapshot` flash/reset helpers, `StopwatchOutputScheduler.CapacityForTest`, `SongModel.*Span`, `AtomicFileHelper`, `HandsFreeJsonContext`, `StoragePathCoordinator`; `Midi`: `WinMmInterop`, `WinMmMidiInput`/`Output` `*ForTest` + reflection-tested `WinMmInterop.midiInOpen` param 2 = `uint`; `App`: `MainWindow.DeferredCompactionCount`, `AccuracyChartControl`/`TopTimelineControl`/`FallingNotesControl`/`SheetMusicControl` `DrawFrame` & `*ForTest`, `AppDiagnostics`, `AppLogTraceListener`, `CrashReporter`, `RollingFileLogSink.TryParseLogFileKey`, `TouchKeyboardService`, `UiaPeerCleanupHelper`, `MainViewModel`/`LibraryViewModel`/`PracticeViewModel`/`ProgressViewModel` test hooks).
- **`HandsFree.Benchmarks`**: **8** IL-referenced `internal` symbols (`AccuracyChartControl`/`FallingNotesControl`/`SheetMusicControl`/`TopTimelineControl.DrawFrame`, `SheetMusicControl.*ForTest`, `PracticeViewModel.UseAsyncBackgroundWork`).
- **`HandsFree.E2E.Tests`**: **0** internal references (public/UIA/process-blackbox only).
- **`HandsFree.App` -> `HandsFree.Core`**: **4** internal references (`SongModel.NotesSpan`, `SongModel.BarsSpan`, `StoragePathResolver.ResolveDefaultAppDataDirectory`).

---

## 7. Pre-Change Benchmark Baseline Summary (All 11 Suites, Release)

Measured in `Release` configuration (`AMD Ryzen 7 7700 8-Core`, 16 logical cores, `.NET 10.0.15`, Windows `10.0.26300`) across 3 sequential in-process runs, 3 sequential live-process runs against isolated `EnableBenchmarkHook=true` single-file R2R binary, and 1 packaging run against `dist/HandsFree-win-{x64,arm64}.zip`. Full tables in `baselines/pre_change_benchmarks/SUMMARY.md`.

| Suite | Key Metric | Baseline Median `[Min..Max]` | Target / Gate |
|---|---|---:|---|
| `startup` | Unmodified external warm | 656.4 ms [652.3..667.1] | `< 2000 ms` |
| `startup` | Cold wall / `first_frame_ms` | 779.4 ms [767.0..783.5] / 553.8 ms [539.6..562.5] | `< 2000 ms` |
| `startup` | Warm wall / `first_frame_ms` | 682.3 ms [669.2..683.2] / 516.6 ms [512.0..525.1] | `< 2000 ms` |
| `idle` | `idle_library` Sys CPU / FPS | 0.065% [0.033..0.081] / 0.00 [0.00..0.00] | `< 5%` 1-core, `0.00` FPS |
| `idle` | `idle_practice` Sys CPU / FPS | 0.057% [0.049..0.106] / 0.00 [0.00..0.00] | `< 5%` 1-core, `0.00` FPS |
| `memory` | `idle` / `sample_loaded` WS | 204.42 MB [204.34..204.44] / 207.16 MB [206.29..208.25] | `< 200 MB` (**FAIL**) |
| `memory` | `dense_split_view` / `after_10_switches` WS | 221.86 MB [221.04..222.28] / 219.67 MB [219.56..220.46] | `< 200 MB` (**FAIL**) |
| `live_playback` | SplitView Peak WS / FPS / Sys CPU | **245.15 MB [244.41..245.78]** / 60.05 [60.05..60.16] / 2.179% [2.179..2.215] | `< 200 MB` (**FAIL**) |
| `midi` | `synthetic_dense_240bars` Import | 3.441 ms [3.283..3.457] (`1177.4 KB`) | 100x target (span parser) |
| `midi` | `synthetic_dense_240bars` HandSplit | 0.012 ms [0.012..0.012] (`23.5 KB`) | Preserve fast path |
| `midi` | `synthetic_dense_240bars` Q1/16 & Q1/32 | 2.936 ms [2.920..2.966] / 2.803 ms [1.526..2.855] | Optimize LUTs + allocs |
| `render` | `PracticeEngine.Update` P50 / Alloc | 1.00 us [1.00..1.10] / 0.0 B [0.0..0.0] | Preserve `0.0 B` |
| `render` | `SheetMusic` 720p P50 / Cold 1st Frame | 502.9 us [493.5..549.1] / 34.02 ms [33.77..34.40] | Preserve `0.0 B` warm |
| `live_loop` | 720p / 1080p SplitView Composite P50 | 1230.5 us [1225.2..1335.2] / 1605.4 us [1587.6..1714.2] | `0.0 B/frame` |
| `resize_thrash` | `SheetMusic` 720p P95 / Rebuilds | 1161.0 us [1114.4..1243.0] / 0 layout, 0 chunk | `0` rebuilds, `0.0 B` |
| `output_jitter` | MIDI->Wake / Scheduler Note Error P95 | 0.10 us [0.10..0.10] / 1.609 ms [0.472..1.624] | Sub-ms under 45ms hitch |
| `multicore` | `MC-1` / `MC-2` / `MC-3` / `MC-4` / `MC-5` | `3.09x` / `2.27 ms` / `15.50 ms` / `0.98 ms` / `0.006 ms` (`128.1 ms` flush) | Preserve MC-1..5; speed up MC-5 flush |
| `packaging` | `win-x64` / `win-arm64` Zip | `46.86 MB` / `44.50 MB` (`R2R=True`, `parity=True`) | `< 80 MiB`, no hook/native |

### 7.1 Post-Change Multi-Run Benchmark Comparison & Test Summary (All 11 Suites, Release)

Measured in `Release` across 3 sequential in-process runs, 3 sequential live-process runs against an isolated `EnableBenchmarkHook=true` single-file R2R binary, and 1 packaging run against clean `EnableBenchmarkHook=false` `dist/HandsFree-win-{x64,arm64}.zip` (`LiveLoopBenchmarks.cs:110,122` warmup `10 -> 150` frames + post-GC `Dispatcher.UIThread.RunJobs()`, `IdleAwareRenderTimer` in `Program.cs` / `MainWindow.axaml.cs`, and Tier 5 fixes `BUG-T5-01..03`, `BUG-T5-09` + `SheetMusicControl.cs:603` UI-thread `try/finally` claim guard). Full machine report in `baselines/post_change_benchmarks/COMPARISON.md` (`comparison.json`: **`PASSED`, `0` failures**). Verified post-edit test suites: **`HandsFree.Core.Tests` `605/605` Passed** (`0` failed, `0` skipped — parallel via `build.ps1` + serial `-- xunit.parallelizeTestCollections=false`), **`T1_R3_06` `10/10` consecutive isolated runs Passed**, and **`HandsFree.E2E.Tests` (`Category!=Arm64Vm`) `246/246` Passed** (`0` failed, `0` skipped).

| Suite | Key Metric | Pre Median `[Min..Max]` | Post Median `[Min..Max]` | Speedup / Delta | Gate Status |
|---|---|---:|---:|---:|---|
| `startup` | Unmodified external warm | 656.39 ms [652.31..667.14] | **489.20 ms** [485.36..492.89] | **1.342x** | `< 2000 ms` (**PASS**) |
| `startup` | Cold wall / `first_frame_ms` | 779.39 ms / 553.80 ms | **575.13 ms** / **364.76 ms** | **1.355x** / **1.518x** | `< 2000 ms` (**PASS**) |
| `startup` | Warm wall / `first_frame_ms` | 682.32 ms / 516.64 ms | **512.17 ms** / **364.60 ms** | **1.332x** / **1.417x** | `< 2000 ms` (**PASS**) |
| `idle` | `idle_library` Sys CPU / FPS | 0.0651% / 0.00 | **0.0325%** [0.0081..0.0488] / **0.00** | **2.003x** / `0->0` | `< 5%` 1-core, `0.00` (**PASS**) |
| `idle` | `idle_practice` Sys CPU / FPS | 0.0569% / 0.00 | **0.0244%** [0.0244..0.0569] / **0.00** | **2.332x** / `0->0` | `< 5%` 1-core, `0.00` (**PASS**) |
| `memory` | `idle` / `sample_loaded` WS | 204.42 MB / 207.16 MB | **174.95 MB** / **35.40 MB** | **1.168x** / **5.852x** | `< 200 MB` (**PASS**) |
| `memory` | `dense_split_view` / `after_10_switches` WS | 221.86 MB / 219.67 MB | **74.65 MB** / **78.52 MB** | **2.972x** / **2.798x** | `< 200 MB` (**PASS**) |
| `live_playback` | SplitView Peak WS / Private / FPS / Sys CPU | 245.15 MB / 204.49 MB / 60.05 / 2.18% | **107.30 MB** / **101.36 MB** / **62.31** / **3.01%** | **2.285x WS** (`-56.2%`) | `< 200 MB`, `>= 55 FPS` (**PASS**) |
| `midi` | `synthetic_dense_240bars` Import (ms / B) | 3.441 ms / 1,205,680 B | **2.124 ms** [2.107..2.131] / **508,384 B** | **1.620x** / **2.372x less alloc** | Parity (**PASS**) |
| `midi` | `synthetic_dense_240bars` HandSplit | 0.0117 ms / 24,016 B | **0.0126 ms** / **24,016 B** | 0.929x / `1.0x` | Preserve fast path (**PASS**) |
| `midi` | `synthetic_dense_240bars` Q1/16 & Q1/32 | 2.936 ms / 2.803 ms | **2.071 ms** / **1.973 ms** | **1.417x** / **1.421x** | LUTs + `BUG-18` (**PASS**) |
| `render` | `PracticeEngine.Update` P50 / Alloc | 1.00 us / 0.0 B | **0.90 us** [0.80..0.90] / **0.0 B** | **1.111x** / `0->0` | `0.0 B` (**PASS**) |
| `render` | `SheetMusic` 720p P50 / Cold 1st Frame | 502.95 us / 34.02 ms | **436.50 us** / **32.84 ms** | **1.152x** / **1.036x** | `0.0 B` warm (**PASS**) |
| `render` | `SheetMusic` 1080p P50 / Cold Alloc | 726.90 us / 818,544 B | **664.30 us** / **698,600 B** | **1.094x** / **1.172x less** | `0.0 B` warm (**PASS**) |
| `live_loop` | 720p / 1080p SplitView Composite P50 / Alloc | 1230.55 us / 1605.40 us | **955.45 us** (`1045.8 FPS`) / **1229.80 us** (`812.6 FPS`), **0.0 B** | **1.288x** / **1.305x** | `0.0 B/frame` (**PASS**) |
| `resize_thrash` | `SheetMusic` 720p P95 / Rebuilds / Alloc | 1161.01 us / 0, 0 / 0.0 B | **1110.36 us** / **0 layout, 0 chunk** / **0.0 B** | **1.046x** / `0->0` | `0` rebuilds, `0.0 B` (**PASS**) |
| `output_jitter` | MIDI->Wake P50 / Scheduler Note Error P95 | 0.10 us / 1.609 ms | **0.10 us** / **0.005 ms** [0.004..0.006] | `1.0x` / **321.8x** | `< 5.0 ms` under 45 ms hitch (**PASS**) |
| `multicore` | `MC-1` / `MC-2` / `MC-3` / `MC-4` / `MC-5` flush | 3.09x / 2.27 ms / 15.50 ms / 0.98 ms / 128.07 ms | **4.73x** / **1.92 ms** / **15.46 ms** / **0.42 ms** / **28.39 ms** | **1.531x** / **1.182x** / **1.003x** / **2.333x** / **4.511x** | `MC-1..5` invariants (**PASS**) |
| `packaging` | `win-x64` / `win-arm64` Zip (`R2R=True`, `parity=True`) | 46.86 MB / 44.50 MB | **46.87 MB** (exe 52.06 MB) / **44.52 MB** (exe 50.36 MB) | `< 80 MiB` | No hook/native (**PASS**) |

### 7.2 Final Post-Change SLOC Summary (`verify_sloc.py`)

| Scope | Files (Cur / Base) | `nb` Cur / Base | `nb` Red% | `nb_nc` Cur / Base | `nb_nc` Red% | Gate (`>= 50%`) |
|---|---:|---:|---:|---:|---:|---|
| `HandsFree.Core` | 30 / 56 | 5,883 / 13,207 | **-55.46%** | 5,360 / 11,333 | **-52.70%** | `<= 6,603` / `<= 5,666` |
| `HandsFree.Midi` | 8 / 8 | 1,569 / 3,330 | **-52.88%** | 1,447 / 3,038 | **-52.37%** | `<= 1,665` / `<= 1,519` |
| `HandsFree.App.cs` (excl. Hook) | 38 / 34 | 8,730 / 16,858 | **-48.21%** | 8,238 / 15,552 | **-47.03%** | *(covered by prod subtotal)* |
| `HandsFree.App.axaml` | 12 / 12 | 1,067 / 3,104 | **-65.62%** | 1,067 / 2,997 | **-64.40%** | `<= 1,552` / `<= 1,498` |
| `BenchmarkHook.cs` | 1 / 1 | 229 / 512 | **-55.27%** | 229 / 506 | **-54.74%** | `<= 256` / `<= 253` |
| `cs_no_hook` | 76 / 98 | 16,182 / 33,395 | **-51.54%** | 15,045 / 29,923 | **-49.72%** | `<= 16,697` / `<= 14,961` |
| **`prod_no_hook`** | **88 / 110** | **17,249 / 36,499** | **-52.74%** | **16,112 / 32,920** | **-51.06%** | `<= 18,249` / `<= 16,460` (**PASS**) |
| **`prod_with_hook`** | **89 / 111** | **17,478 / 37,011** | **-52.78%** | **16,341 / 33,426** | **-51.11%** | `<= 18,505` / `<= 16,713` (**PASS**) |

### 7.3 Functional Digest & `BUG-18` Equivalence Summary (`FunctionalDigestProbe`)

Comparing `pre_change_digest.json` vs `post_change_digest.json`:
- **100% Exact Match**: `samples/c_major_scale.mid`, `samples/simple_two_hands.mid`, `samples/tempo_and_meter_changes.mid`, and `engine_replay` (`FinalState=Completed`, `Perfect=13, Good=1, Ok=0, Miss=1, Wrong=1, MaxCombo=12, Accuracy=85.9375%`).
- **`benchmarks/generated/synthetic_dense_240bars.mid`**: 100% exact match on `note_count` (`5939`), `bar_count` (`240`), `tempo_count` (`16`), `time_signature_count` (`12`), `key_signature_count` (`10`), `notes_sha256`, `metadata_sha256`, `hand_split` (`right=3651, left=2288, ignored=0`), and `quantize_16`/`quantize_32` structural counts (`measure_count=240`, `chord_event_count=4945/5005`, `notehead_count=6090`, `beam_group_count=1369`). **Only** `quantize_16.score_sha256` (`e99e64f8... -> 07c6cebc...`) and `quantize_32.score_sha256` (`cfe89cfb... -> b77a398e...`) differ due to the intentional `BUG-18` fix across the 99 mixed attack + incoming-tie barline chords.

---

## 8. Stage 1 -> Stage 2 Traceability Matrix

Every bug (`BUG-01..58`), bottleneck (`OPT-01..10`), and preservation contract (`PRES-01..09`) is tracked below through M1–M5 verification.

### 8.1 Bug Resolution Traceability (`BUG-01`..`BUG-58`)
| ID | Target Milestone | Status | Verification Evidence *(populated in M1–M5)* |
|---|---|---|---|
| **BUG-01** | M1 | `RESOLVED` | `RunHistoryStore.cs` (`PersistRunCore` returns `false` on lock/IO fail; `PendingRunEntry.NeedsLibraryUpdate` defers & propagates `_libraryService` updates on flush/retry); verified by `StorageDurabilityTests` + `StorageBugRegressionTests.BUG01_*` (Option A) |
| **BUG-02** | M1 | `RESOLVED` | `JsonIndexStore.cs` / `LibraryService.cs` (quarantine + unconditional atomic `"[]"` rewrite when corrupt entries dropped); verified by `StorageBugRegressionTests.BUG02_*` & `LibraryServiceTests` |
| **BUG-03** | M1 | `RESOLVED` | `HandsFreeJsonContext.cs` (`ReadEnum<TEnum>` enforces `Enum.IsDefined`; null string props coalesce to defaults); verified by `StorageBugRegressionTests.BUG03_*` |
| **BUG-04** | M1 | `RESOLVED` | `StoragePathCoordinator.cs` (`_ownerThreadId` re-entrancy guard in `ExecuteSync` + all `_execGate` paths); verified by `StorageBugRegressionTests.BUG04_*` |
| **BUG-05** | M2 | `RESOLVED` | `MidiDeviceManager.cs` (single lazily allocated `System.Threading.Timer` `_debounceTimer` guarded by `lock (_sync)` and disposed outside locks, replacing per-burst `_debounceCts` + `Task.Delay`); verified by `MidiReliabilityRegressionTests.BUG05_*` & `MidiDeviceManagerTests` |
| **BUG-06** | M2 | `RESOLVED` | `WinMmMidiInput.cs` (`ConcurrentQueue<(IntPtr Handle, long Epoch, bool IsError)> _pendingDisconnects` + `Volatile.Read(ref _callbackEpoch) == epoch` guard + drain under `_lifecycleLock` + clear in `CloseInternalLocked`, preserving `0 B` `MIM_DATA` path); verified by `MidiReliabilityRegressionTests.BUG06_*` & `M1MidiReliabilityTests` |
| **BUG-07** | M2 | `RESOLVED` | `PracticeEngine.cs` (`chordReachTicks` clamped via `SongMsToTicks`, `Math.Max(_waitEnteredTicks, nowTicks)` clamp upper bound, and `IsDualLayerDuplicate` guard in `HandleEventDuringWait`); verified by `PracticeEngineRegressionTests.BUG07_*`, `603/603` `Core.Tests`, & `FunctionalDigestProbe` (`engine_replay` 100% match) |
| **BUG-08** | M1 | `RESOLVED` | `NotationModels.cs` (`QuantizedNotehead` preserves 6-arg ctor/Deconstruct + adds `IsTiedFromPrevious`/`IsTiedToNext`) & `SheetMusicQuantizer.cs` (`RawNoteheadDraft.IsTiedOut` per-notehead continuation); verified by `SheetMusicQuantizerRegressionTests.BUG08_*` & `verify_api_parity.ps1` |
| **BUG-09** | M4 | `RESOLVED` | `src/HandsFree.App/Diagnostics/CrashReporter.cs` (`HashSet<Exception>(ReferenceEqualityComparer.Instance)` bounded to `MaxReportsPerProcess`, non-reentrant `_persistenceFlushGate` outside `_sync`, `750 ms` timeout); verified by `DiagnosticsRegressionTests.BUG09_*`, `AppDiagnosticsTests`, `T4_09` |
| **BUG-10** | M4 | `RESOLVED` | `src/HandsFree.App/Diagnostics/RollingFileLogSink.cs` (severity-gated immediate flush, buffered writes, `latest.Refresh()` before reading size, coalesced async `DrainPendingPrune()` outside `_sync` drained in `Flush()`/`Dispose()`); verified by `DiagnosticsRegressionTests.BUG10_*`, `AppDiagnosticsTests` |
| **BUG-11** | M3, M4 | `RESOLVED` | M3 `Controls/` (`SheetMusicControl`, `FallingNotesControl`) + M4 `Program.cs` (`[Win32RenderingMode.Software]`, `DirectComposition`/`RedirectionSurface`) & `MainWindow.axaml*` (deferred modal load, input-pane subscription on focus, 2-pass post-song `LOH` compact) + M5 Tier 3 `Win32WindowHelper.TrimWorkingSet()` (`MainWindow.Win32.cs:27-30`, `MainWindow.axaml.cs`) + M5 Tier 4 `IdleAwareRenderTimer` (`Program.cs`, `MainWindow.axaml.cs`, keeping `[1500, 3500 ms]` settled idle CPU `0.00%–1.55% < 5.0%`); verified by `T3_R3_01b` (`PASS`), `T4_09` (`PASS`), M5 3-run `memory` (`idle 174.54 MB`, `dense_split_view 72.50 MB`) & `live_playback` (`106.41 MB [104.95..117.05]` peak WS `<200 MB`, `100.55 MB` Private, `61.45 [60.76..61.85]` FPS) |
| **BUG-12** | M4 | `RESOLVED` | `src/HandsFree.App/Input/UiaPeerCleanupHelper.cs` (`ClearPeerTree` unconditional `root` peer + `_focus` check outside Win32 UIA branch, locked `IDictionaryEnumerator`, `[ThreadStatic]` scratch buffers); verified by `UiaPeerCleanupHelperTests`, `UiCleanupRegressionTests`, `T3_R3_01b` |
| **BUG-13** | M3 | `RESOLVED` | `SheetGlyphSet` ref-counted immutable SMuFL glyph blobs + `ScoreLayoutSnapshot.BarNumBlobs` + 4-paint worker `SkiaPaintBundle`; eliminates `WorkerSkiaContext` & per-measure `SKTextBlob.Create` in chunks; `SkiaRegressionTests.BUG13` pass, `MC-2` `120/120` chunks, cold 1st frame alloc `682.2 KB` (`698,600 B`, 1080p) / `1,768.7 KB` (`1,811,168 B`, 720p), Skia native footprint reduced (`SheetMusicControl.cs`, `SheetGlyphSet.cs`) |
| **BUG-14** | M1 | `RESOLVED` | `JsonIndexStore.cs` (`RunHistoryStore` rewrites `"[]"` after quarantine) & `AtomicFileHelper.cs` (`TryQuarantineCorruptFile` uses `overwrite: false` + collision suffix loop); verified by `StorageBugRegressionTests.BUG14_*` |
| **BUG-15** | M1 | `RESOLVED` | `LibraryService.cs` (`IsValidEntry` validates finite/non-negative duration/counts, `[0,100]` `BestScore`, `[0,127]` `SplitPoint`, valid `TrackHandOverrides`); verified by `StorageBugRegressionTests.BUG15_*` |
| **BUG-16** | M1 | `RESOLVED` | `RunHistoryStore.cs` (`RemoveRunsForSongCore` purges `_pendingRuns`/`_coalescedQueue` before `TryLoadIndex` check); verified by `StorageBugRegressionTests.BUG16_*` |
| **BUG-17** | M1 | `RESOLVED` | `SheetMusicQuantizer.cs` (`RoundClampedSlots` saturating `double -> int`); verified by `SheetMusicQuantizerRegressionTests.BUG17_*` |
| **BUG-18** | M1 | `RESOLVED` | `SheetMusicQuantizer.cs` (`anyTiedFromPrevious |= raw.IsTiedIn`); verified by `SheetMusicQuantizerRegressionTests.BUG18_*` + M5 `FunctionalDigestProbe` (`synthetic_dense_240bars.mid` `q16` `e99e64f8... -> 07c6cebc...`, `q32` `cfe89cfb... -> b77a398e...` across the 99 mixed attack+incoming-tie barline chords; all structural counts, `samples/*`, and `engine_replay` 100% match) |
| **BUG-19** | M2 | `RESOLVED` | `MetronomeScheduler.cs` (`int denominator = bar.Denominator > 0 ? bar.Denominator : 4;` in both `LoadSong` and `PrepareCountIn`); verified by `PracticeEngineRegressionTests.BUG19_*` (`0` and `-4`) |
| **BUG-20** | M1 | `RESOLVED` | `MidiFileImporter.cs` (bounds-checked `trackHands[n.TrackIndex]` + unified `SortAndFilterMeta` & `AdvanceTempoCursorMs`); verified by `MidiFileImporterTests` & `FunctionalDigestProbe` |
| **BUG-21** | M2 | `RESOLVED` | `KeyboardMidiMapper.cs` (`byte[128] _pitchRefCounts` refcounted `NoteOff` only at `0`, `ReleaseAll` clears state before emitting one `NoteOff` per distinct pitch, enum math + `NamedKeyLookup`); verified by `MidiReliabilityRegressionTests.BUG21_*` & `KeyboardMidiMapperTests` |
| **BUG-22** | M2 | `RESOLVED` | `WinMmMidiInput.cs` & `WinMmMidiOutput.cs` (`GetDevices()` hoisted before `_lifecycleLock` and all `StateChanged?.Invoke` calls moved outside `_lifecycleLock` with `_stateVersion` causal ordering); verified by `MidiReliabilityRegressionTests.BUG22_*` & `WinMmSmokeTests` |
| **BUG-23** | M1 | `RESOLVED` | `Models/SongModels.cs` (`TickToTimeMs` clamps `deltaTicks >= 0` & result `>= 0.0`); verified by `SongModelSpanTests.BUG23_*` |
| **BUG-24 (APP-01)** | M4 | `RESOLVED` | `src/HandsFree.App/BenchmarkHook.cs` (removed dead `CreateMainViewModel()` duplicate wiring); verified by `BenchmarkHook` build + `startup/idle/memory/live_playback` benchmark suites |
| **BUG-25 (APP-02)** | M4 | `RESOLVED` | `src/HandsFree.App/BenchmarkHook.cs` (`await PracticeSongAsync(...)` in `RunIdleScenarioAsync` and `RunMemoryScenarioAsync` instead of fire-and-forget `PracticeSongCommand.Execute(...)`); verified by `idle/memory` live benchmark runs |
| **BUG-26 (APP-03)** | M4 | `RESOLVED` | `src/HandsFree.App/BenchmarkHook.cs` (`WriteTelemetry(..., swallowErrors: true)` covering `WriteStartupTelemetry`); verified by M4 source/diff review (`BenchmarkHook.cs` `WriteTelemetry`) + live `startup` telemetry (`HandsFree.Benchmarks` `StartupBenchmarks`) & `R5BenchmarksBuildAndArm64VerificationTests` |
| **BUG-27 (APP-04)** | M4 | `RESOLVED` | `src/HandsFree.App/MainWindow.axaml` & `MainWindow.axaml.cs` (`<UserControl Name="PostRunSummaryOverlay\|CalibrationOverlay\|HelpOverlay" .../>` hosts without eager overlay child or startup `UnloadContent`; `EnsureContentLoaded` sets `host.Content = view`); verified by `UiCleanupRegressionTests.BUG27_*` and M5 Tier 1 reconciliation (`R1LayoutAndHighDpiTests.cs:143-145`, `Workflow_R1MultiResolutionAndDpiTests.cs:287-288`; `0` legacy `FindControl<ShortcutsHelpOverlay>` calls remaining) |
| **BUG-28 (APP-05)** | M4 | `RESOLVED` | `src/HandsFree.App/MainWindow.axaml.cs` (`OnClosed` clears `PracticeWorkspace.DataContext = null`, calls `PracticeWorkspace.DisposeResources()`, runs `UiaPeerCleanupHelper.ReleaseDetachedPeers(this, PracticeWorkspace)` before `SKGraphics.PurgeAllCaches()`) & `Views/PracticeView.axaml.cs` (`DisposeResources()` disposes Skia controls); verified by `UiCleanupRegressionTests.BUG28_*` |
| **BUG-29 (APP-06)** | M4 | `RESOLVED` | `src/HandsFree.App/MainWindow.axaml.cs` (`HandleOverlayPropertyChanged` removes duplicate `PurgeSkiaAndCompactGc()` — single compaction per modal close); verified by M4 source/diff review (`MainWindow.axaml.cs` `HandleOverlayPropertyChanged`) + `UiCleanupRegressionTests.BUG27_*` & `M4HeadlessUiTests` |
| **BUG-30 (APP-07)** | M4 | `RESOLVED` | `src/HandsFree.App/MainWindow.Win32.cs` (`PreClampDefaultFrameBeforeShow` & `ClampInitialFrameToWorkingArea` guard `Width`/`Height` with `double.IsFinite(...)`); verified by M4 source/diff review (`MainWindow.Win32.cs` `double.IsFinite` guards) + `R1LayoutAndHighDpiTests` |
| **BUG-31 (APP-08)** | M3 | `RESOLVED` | Deleted unused `_gridPaint`, `_tickPaint`, `_laneDividerPaint`, `_hitLinePaint` fields & allocations; consolidated into `SkiaPaintBundle` (`AccuracyChartControl.cs`, `TopTimelineControl.cs`, `FallingNotesControl.cs`) |
| **BUG-32 (APP-09)** | M3 | `RESOLVED` | Extracted `SyncSongLocked(SongModel?)`; removed `NotifySongChanged(song)` -> `InvalidateVisual()` calls from inside `DrawFrameCore` under `_drawSync` (`FallingNotesControl.cs`, `TopTimelineControl.cs`) |
| **BUG-33 (APP-10)** | M3 | `RESOLVED` | Merged duplicate `7.5f` fonts/blobs into `_compactFont`/`_compactNoteBlobs`; replaced eager `4x128=512` `SKTextBlob` prealloc with song-pitch mask warming + lazy lookup (`FallingNotesControl.cs`); `0.0 B/frame` steady state (`RenderAndEngineBenchmarks` & `LiveLoopBenchmarks` 720p) + Skia native footprint reduced |
| **BUG-34 (APP-11)** | M3 | `RESOLVED` | Guarded `ShowNoteNames`, `IsDarkTheme`, `IsKeyboardOnly` getters under `lock (_drawSync)`; avoided holding `_drawSync` during `IsKeyboardOnly` -> `ReleaseAllTouchKeys()` (`FallingNotesControl.cs`, `TopTimelineControl.cs`, `AccuracyChartControl.cs`) |
| **BUG-35 (APP-12)** | M3 | `RESOLVED` | Replaced global `IsVisibleProperty.Changed.AddClassHandler<Visual>` with scoped instance-level ancestor `PropertyChanged` subscriptions active only while touch keys are held (`FallingNotesControl.cs`) |
| **BUG-36 (APP-13)** | M3 | `RESOLVED` | Eliminated dual `WorkerSkiaContext` duplication, cleared cached chunk/overlay pictures when `IsVisible` transitions to `false`, and added distance-based eviction above `MaxRetainedChunks = 160` (`SheetMusicControl.cs`), cutting Skia native footprint while keeping `MC-2` `120/120` chunks & `0` resize rebuilds |
| **BUG-37 (APP-14)** | M3 | `RESOLVED` | Guarded `IsDarkTheme`, `ShowNoteNames`, `RightHandHexColor`, `LeftHandHexColor`, `SetEngine`, and `*ForTest`/inspection helpers under `lock (_drawSync)` with `InvalidateVisual()` strictly outside `_drawSync`; `SkiaRegressionTests.BUG37` pass (`SheetMusicControl.cs`) |
| **BUG-38 (APP-15)** | M3 | `RESOLVED` | Removed `_manualScrollOffsetX = scrollX - autoScrollX` side effect from `DrawFrameCore`; preserved wheel/pan delta behavior; `SkiaRegressionTests.BUG38` & `Core.Tests` `603/603` pass (`SheetMusicControl.cs`) |
| **BUG-39 (APP-16)** | M3 | `RESOLVED` | Unsubscribed `_touchHoldTimer.Tick -= OnTouchHoldTimerTick` and nulled `_touchHoldTimer` in `DisposeTouchHoldTimer()` from `Dispose()` & `OnDetachedFromVisualTree()` (`TopTimelineControl.cs`) |
| **BUG-40 (APP-17)** | M4 | `RESOLVED` | `src/HandsFree.App/ViewModels/CalibrationViewModel.cs` (`CalibrationState.Idle` checked inside `_calibratorLock` before `_calibrator.DrainTo(...)`); verified by `ViewModelAndInputRegressionTests.BUG40_*` |
| **BUG-41 (APP-18)** | M4 | `RESOLVED` | `src/HandsFree.App/ViewModels/ProgressViewModel.cs` (`CtsSlot` thread-safe CTS lifecycle for load/export/refresh + `EnsureLoaded()` preserved); verified by `ViewModelAndInputRegressionTests.BUG41_*` |
| **BUG-42 (APP-19)** | M4 | `RESOLVED` | `src/HandsFree.App/ViewModels/SettingsViewModel.cs` & `MainViewModel.cs` (eliminated double persist on `OutputMode`; `_settings.OutputMode` synchronized directly); verified by `ViewModelAndInputRegressionTests.BUG42_*` |
| **BUG-43 (APP-20)** | M4 | `RESOLVED` | `src/HandsFree.App/ViewModels/LibraryViewModel.cs` (`CtsSlot` thread-safe CTS lifecycle for import/delete/hydration/split persistence); verified by `ViewModelAndInputRegressionTests.BUG43_*` |
| **BUG-44 (APP-21)** | M4 | `RESOLVED` | `src/HandsFree.App/ViewModels/LibraryViewModel.cs` (`_practiceCts` + `_practiceVersion` monotonic guard + `_deferNextSelectionHydration` + bounded `_backgroundIoTask` wait in `Dispose()`); verified by `ViewModelAndInputRegressionTests.BUG44_*` |
| **BUG-45 (APP-22)** | M4 | `RESOLVED` | `src/HandsFree.App/ViewModels/LibraryViewModel.cs` (debounced async `SplitPoint` persistence via `CtsSlot` gated by `UseAsyncBackgroundWork`, tracked via `_backgroundIoTask`); verified by `ViewModelAndInputRegressionTests.BUG45_*` |
| **BUG-46 (APP-23)** | M4 | `RESOLVED` | `src/HandsFree.App/ViewModels/PracticeViewModel.cs` (`CtsSlot` thread-safe CTS lifecycle for play/resume/preview); verified by `ViewModelAndInputRegressionTests.BUG46_*` |
| **BUG-47 (APP-24)** | M4 | `RESOLVED` | `src/HandsFree.App/ViewModels/PracticeViewModel.cs` (`!double.IsFinite(...)` guard clamping non-finite speed scale); verified by `ViewModelAndInputRegressionTests.BUG47_*` |
| **BUG-48 (APP-25)** | M4 | `RESOLVED` | `src/HandsFree.App/ViewModels/MainViewModel.cs` (`_initialDeviceRefreshTask` tracked & waited with bounded timeout in `Dispose()` before manager disposal); verified by `ViewModelAndInputRegressionTests.BUG48_*` |
| **BUG-49 (APP-26)** | M4 | `RESOLVED` | `src/HandsFree.App/MainWindow.axaml.cs` & `ViewModels/MainViewModel.cs` (`HandleKeyUp` returns `false` during calibration; `OnWindowKeyUp` passes `false` through for pressed `Button` and prevents spurious Space/Enter button activation); verified by `ViewModelAndInputRegressionTests.BUG49_*` |
| **BUG-50 (APP-27)** | M4 | `RESOLVED` | `src/HandsFree.App/ViewModels/ViewModelHelpers.cs`, `SettingsViewModel.cs`, `PracticeViewModel.cs` (`PostResync(...)` UI-thread resync without transiently emitting invalid clamped values); verified by `ViewModelAndInputRegressionTests.BUG50_*` |
| **BUG-51 (APP-28)** | M4 | `RESOLVED` | `src/HandsFree.App/Input/InputPaneOcclusionHelper.cs` (`InputPaneOcclusionController`), `Views/CalibrationDialog.axaml.cs`, `Views/SettingsView.axaml.cs`, `Views/ShortcutsHelpOverlay.axaml.cs` (removed `ConditionalWeakTable` & `GetVisualDescendants()`, direct refs + symmetric attach/detach); verified by M4 source/diff review + `M4TouchUiaOskTests`, `R1LayoutAndHighDpiTests` & `R2TouchTargetsAndUiaTests` |
| **BUG-52 (APP-29)** | M4 | `RESOLVED` | `src/HandsFree.App/Views/LibraryView.axaml.cs` & `Views/ProgressView.axaml*` (symmetric `_handlersAttached`, unified import helper + post-await `IsAttachedToVisualTree()`/`ReferenceEquals` checks; replaced per-row `SizeChanged` with `ProgressHistoryListBox.ContainerPrepared` + M5 Tier 1 `DispatcherPriority.Loaded` deferred column sync); verified by M4 source/diff review (`LibraryView.axaml.cs`, `ProgressView.axaml.cs`) + `M4HeadlessUiTests` & `Fluent2ViewsRegressionTests` |
| **BUG-53 (APP-30)** | M4 | `RESOLVED` | `src/HandsFree.App/Input/KeyboardInputRouter.cs` (`!hasCtrl && !hasAlt` modifier check on `isPostRunSummaryOpen`, deduplicated help check, tuple piano map); verified by `ViewModelAndInputRegressionTests.BUG53_*` |
| **BUG-54 (APP-31)** | M4 | `RESOLVED` | `src/HandsFree.App/Input/TouchKeyboardService.cs` (conservative `IPTip_Main_Window` `IsWindowVisible` + `!DWMWA_CLOAKED` check); verified by M4 source/diff review (`TouchKeyboardService.cs`) + `M4TouchUiaOskTests` |
| **BUG-55 (APP-32)** | M4 | `RESOLVED` | `src/HandsFree.App/Input/UiaPeerCleanupHelper.cs` (locked `IDictionaryEnumerator` over backing `Hashtable` + `[ThreadStatic]` scratch buffers, preserving all 13 reflection targets at `UiaPeerCleanupHelper.cs:48-63`, including `AutomationPeer.ChildrenChanged` & `AutomationPeer.PropertyChanged` added in M5 Tier 1); verified by `UiaPeerCleanupHelperTests` & `UiCleanupRegressionTests` |
| **BUG-56 (APP-33)** | M4 | `RESOLVED` | `src/HandsFree.App/Audio/MetronomeAudioService.cs` (`WinMmWaveClickPlayer` unconditionally invokes `PlaySoundW(IntPtr.Zero, IntPtr.Zero, SndSync)` before freeing pinned `GCHandle`s, preserving `PRES-09`); verified by M4 source/diff review (`MetronomeAudioService.cs`) + `M1MidiReliabilityTests`, `SkiaZeroAllocTests` & `R4WinMmAndFp10ProtocolTests` |
| **BUG-57 (APP-34)** | M4 | `RESOLVED` | `src/HandsFree.App/Diagnostics/AppDiagnostics.cs` (copies sink ref under `lock (Sync)` and executes `sink.Write(...)` outside lock); verified by M4 source/diff review (`AppDiagnostics.cs`) + `AppDiagnosticsTests` |
| **BUG-58 (APP-35)** | M4 | `RESOLVED` | `src/HandsFree.App/Diagnostics/RollingFileLogSink.cs` (`DrainPendingPrune()` offloaded outside `_sync` and drained in `Flush()`/`Dispose()`; `latest.Refresh()` before length check); verified by M4 source/diff review (`RollingFileLogSink.cs`) + `AppDiagnosticsTests` & `DiagnosticsRegressionTests.BUG10_*` |

### 8.2 Bottleneck Optimization Traceability (`OPT-01`..`OPT-10`)
| ID | Target Milestone | Status | Verification Evidence *(populated in M1–M5)* |
|---|---|---|---|
| **OPT-01** | M1 | `RESOLVED` | Zero-alloc `ReadOnlySpan<byte>` SMF Type 0/1 parser + `ArrayPool<byte>` + `MC-4` parallel track parse (`MidiFileImporter.cs`): M5 3-run median `synthetic_dense` Import `3.441 -> 2.118 ms` (`1.625x`, alloc `1,205,680 -> 508,384 B` [`2.372x` less]), `MC-4` `0.98 -> 0.48 ms` (`2.042x`, alloc `722.1 -> 317.2 KB`), `MC-1` speedup `3.09x -> 4.73x`, 100% `notes_sha256`/`metadata_sha256` match |
| **OPT-02** | M1 | `RESOLVED` | Option A `File.OpenHandle` stamp-validated in-memory indices (`LibraryIndexState`, `RunHistoryIndexState`, `SettingsCacheState`) + coalesced `MC-5` batch writes (`RunHistoryStore`, `SettingsStore`, `LibraryService`): warm `GetBySong`/`GetBestScore` `58.9 us`/`57.2 us` vs `1352.5 us` cold (`23.0x`/`23.6x`, `-99.85%` alloc); M5 3-run `MC-5` enqueue `0.006 -> 0.001 ms` (`6.0x`), flush `128.07 -> 27.23 ms` (`4.703x`) |
| **OPT-03** | M1 | `RESOLVED` | O(1) `BitOperations.LeadingZeroCount` `PickLargestStandardChunk` + pooled `ResolveBars` (`SheetMusicQuantizer.cs`): M5 3-run median `synthetic_dense` Q16 `2.936 -> 2.079 ms` (`1.412x`), Q32 `2.803 -> 1.982 ms` (`1.414x`), 100% match across `samples/*` and `synthetic_dense` structural counts (`q16`/`q32` `score_sha256` updated solely for intentional `BUG-18` 99-chord barline tie fix) |
| **OPT-04** | M2 | `RESOLVED` | `WinMmInterop.cs` (`WinMmDeviceListHelper` `[ThreadStatic]` `O(N)` `NormalizeDeviceOrdinals` & `EnumerateWinMmDevices` cached `ReadOnlyCollection<MidiDeviceInfo>` across `WinMmMidiInput`, `WinMmMidiOutput`, `MidiDeviceManager`); verified by `WinMmSmokeTests`, `MidiDeviceManagerTests`, & `verify_api_parity.ps1` (`0` failures) |
| **OPT-05** | M2 | `RESOLVED` | `MidiDeviceManager.cs` (reusable `System.Threading.Timer` `_debounceTimer` under `lock (_sync)` eliminating per-burst `CancellationTokenSource` + `Task.Delay` allocations); verified by `MidiReliabilityRegressionTests.BUG05_*` & `MidiDeviceManagerTests` |
| **OPT-06** | M4 | `RESOLVED` | `Program.cs` (`[Win32RenderingMode.Software]`, `DirectComposition`/`RedirectionSurface`, `IdleAwareRenderTimer`) + `MainWindow.axaml*` (deferred modal load, focus-gated input-pane hook, 2-pass post-song `LOH` compact, idle-pulse gating) + M5 Tier 3 `Win32WindowHelper.TrimWorkingSet()`; M5 3-run `live_playback` `peak_WS=106.41 MB [104.95..117.05]` (`<200 MB`), `peak_Private=100.55 MB`, `61.45 [60.76..61.85]` FPS; `startup` `cold=565.17 ms`, `warm=511.48 ms`, `unmodified_warm=484.53 ms`; `T3_R3_01b` & `T4_09` (`0.00%–1.55%` settled idle CPU) pass |
| **OPT-07** | M4 | `RESOLVED` | `src/HandsFree.App/Diagnostics/RollingFileLogSink.cs` (severity-gated immediate flush for `Warn`/`Error`/`Critical`, buffered writes for `Info`/`Debug`, async coalesced `DrainPendingPrune()`); verified by `DiagnosticsRegressionTests` & `AppDiagnosticsTests` |
| **OPT-08** | M4 | `RESOLVED` | `src/HandsFree.App/Diagnostics/CrashReporter.cs` (non-reentrant `_persistenceFlushGate` outside `_sync`, `750 ms` wait cap, `MaxReportsPerProcess`-bounded `HashSet<Exception>`); verified by `DiagnosticsRegressionTests` & `AppDiagnosticsTests` |
| **OPT-09** | M3 | `RESOLVED` | Ref-counted shared `SheetGlyphSet` + lazy/song-warmed `SKTextBlob` + dead `SKPaint` removal + `SkiaPaintBundle`/`SkiaDrawOperation`/`SkiaSurfaceCache` consolidation (`src/HandsFree.App/Controls/` `0.0 B/frame` steady state; M5 3-run `render` cold 1st frame `32.73 ms / 1,811,168 B` [`1,768.7 KB`] at 720p, `8.80 ms / 698,600 B` [`682.2 KB`] at 1080p) |
| **OPT-10** | M4 | `RESOLVED` | `src/HandsFree.App/ViewModels/LibraryViewModel.cs` (`CtsSlot` debounced async `SplitPoint` persistence gated by `UseAsyncBackgroundWork`, tracked via `_backgroundIoTask`); verified by `ViewModelAndInputRegressionTests.BUG45_*` |

### 8.3 Preservation Contract Traceability (`PRES-01`..`PRES-09` & API/SLOC/Parity)
| ID | Target Milestone | Status | Verification Evidence *(populated in M1–M5)* |
|---|---|---|---|
| **PRES-01** | M2, M5 | `VERIFIED` | `PracticeEngine.Update` (`0.90 us`, `0.0 B/frame` across 3 M5 runs) & `PracticeRenderSnapshot` zero-alloc + `TryGetNextWakeTicks`; verified by `render`, `PracticeEngineTests`, `SkiaZeroAllocTests`, `605/605` Core, `246/246` E2E |
| **PRES-02** | M2, M5 | `VERIFIED` | `StopwatchOutputScheduler` min-heap + `SpinWait` (`spin.SpinOnce(sleep1Threshold: -1)`) + `WinMmTimerResolutionProvider` (2000 ms idle hysteresis + `PracticeEngine` session scope): M5 3-run `output_jitter` `wake=0.10 us`, `scheduler_note_error p95=0.005 ms [0.004..0.006] (< 5.0 ms)` under 45 ms hitches; verified by `PracticeOutputSchedulerTests`, `M2ConcurrencyAndPerfTests`, `Tier5HardeningTests.BUG_T5_09_*`, `T1_R3_06` 10/10 |
| **PRES-03** | M2, M5 | `VERIFIED` | `HandSplitter` 128-bin pitch histogram median fast path (`0.0126 ms` on `synthetic_dense_240bars`): `HandSplitterTests`, `FunctionalDigestProbe` (`hand_split` SHA-256 100% match across all 4 workloads) |
| **PRES-04** | M1, M5 | `VERIFIED` | `SheetMusicQuantizer` `[ThreadStatic]` `QuantizerScratch` + `ArrayPool` prefix-sum scatter + `BuildSpellingLut`/`KeyAltsLut` + `MC-3`: M5 3-run `MC-3=15.46 ms` (vs `15.50 ms`), `Q16=2.071 ms` (`1.417x`), `Q32=1.973 ms` (`1.421x`); verified by `SheetMusicQuantizerTests`, `SheetMusicQuantizerRegressionTests`, `M2ConcurrencyAndPerfTests` |
| **PRES-05** | M1, M5 | `VERIFIED` | `MidiFileImporter` `MC-4` parallel Type-1 parse (`0.42 ms` [`2.333x`] / `317.2 KB` [`2.276x` less]), `MC-1` (`4.73x`), `MidiImportLimits`, and `SongModel.*Span` accessors preserved; verified by `MidiImportLimitsTests`, `SongModelSpanTests`, `FunctionalDigestProbe` (100% `notes_sha256`/`metadata_sha256` match) |
| **PRES-06** | M2, M5 | `VERIFIED` | WinMM callback timestamping, 4096-slot `MidiInputQueue`, Dekker barrier, `ReentrantSpinGate`, dirty-channel mask, FP-10 > Roland priority; verified by `M1MidiReliabilityTests`, `MidiDeviceManagerTests`, `MidiInputQueueTests`, `WinMmSmokeTests`, `R4WinMmAndFp10ProtocolTests`, `Workflow_PortContentionAndHotplugTests` |
| **PRES-07** | M1, M5 | `VERIFIED` | `StoragePathCoordinator` `MC-5` single-writer FIFO + `AtomicFileHelper` atomic replace (`enqueue=0.001 ms`, `flush=28.39 ms` [`4.511x`]); verified by `AtomicFileHelperTests`, `StorageDurabilityTests`, `StorageBugRegressionTests`, `605/605` Core, `246/246` E2E |
| **PRES-08** | M3, M5 | `VERIFIED` | Skia zero-alloc `DrawFrame` (`render` & `live_loop` `0.0 B/frame`), 1 px `resize_thrash` (`0` layout/chunk rebuilds, `0.0 B/step`), `MC-2` lazy+parallel chunks (`120/120` recorded, `1.92 ms` cold), `FluentSkiaTypography`; verified by `SkiaZeroAllocTests`, `SkiaRegressionTests`, `compare_benchmarks.py` (`0` failures) |
| **PRES-09** | M4, M5 | `VERIFIED` | `idle_library`/`idle_practice` `0.00` FPS (`0.0325%`/`0.0244%` sys CPU), `IdleAwareRenderTimer` (`T4_09` `< 5%` settled idle CPU), `PackKeyMasks`, coalesced GC, deferred startup (`489.20 ms` unmodified warm, `512.17 ms` warm wall), pinned WAV click, `ReplaceAll`, `live_playback` (`107.30 MB` WS, `62.31 FPS`), `packaging` (`win-x64` `46.87 MB`, `win-arm64` `44.52 MB`, `R2R=True`, `Assert-NoBenchmarkHook` pass), `T3_R3_01b` & `T4_09` pass (`246/246` E2E) |
| **PRES-API** | M1–M5 | `VERIFIED` | `verify_api_parity.ps1 -Mode compare` against `pre_change_api_surface.json`: **`API PARITY PASSED (0 failures)`**, `skipped: []` across all public/protected types (`67` Core, `8` Midi, `41` App), `InternalsVisibleTo` consumer symbols, AXAML `x:Name`/`AutomationProperties.Name`/keys/classes, CLI flags, env vars, and MSBuild invariants |
| **PRES-SLOC** | M1–M5 | `VERIFIED` | `verify_sloc.py` **PASS** (`>= 50%` on both `nb` and `nb_nc`): `prod_no_hook` `88` files, **`17,249 nb` (`-52.74%` <= `18,249`)** / **`16,112 nb_nc` (`-51.06%` <= `16,460`)**; `prod_with_hook` `89` files, **`17,478 nb` (`-52.78%` <= `18,505`)** / **`16,341 nb_nc` (`-51.11%` <= `16,713`)**; `cs_no_hook` **`16,182 nb` (`-51.54%`)** |

### 8.4 Tier 5 White-Box Adversarial Hardening (`BUG-T5-01`..`BUG-T5-03`, `GAP-T5-04`..`GAP-T5-08`, `BUG-T5-09`)
| ID | Component | Status | Verification Evidence *(Tier 5)* |
|---|---|---|---|
| **BUG-T5-01** | `src/HandsFree.App/Controls/SheetMusicControl.cs` | `RESOLVED` | `StartBackgroundChunkWorkers` and UI-thread `DrawVisibleMeasures` (`SheetMusicControl.cs:603`) resolve `ClaimStates[c]` inside `try/finally` guards (`claimResolved` / `stored`), resetting `ClaimStates[c] = 0` inside `lock (state.Sync)` whenever `Pictures[c] is null` on eviction/cap/cancellation/exception; verified by `Tier5HardeningTests.BUG_T5_01_SheetMusicControl_Over160Chunks_EvictsDistantChunksAndNeverLeaksClaimStates` (`360` bars / `180` chunks) |
| **BUG-T5-02** | `src/HandsFree.App/ViewModels/LibraryViewModel.cs` | `RESOLVED` | `ResetSplitPointAsync` captures `SelectedSong` (`target`) before `await HydrateSelectedSongAsync()` and assigns `HandSplitter.DefaultSplitPoint` only when `!_disposed && ReferenceEquals(SelectedSong, target) && _isSelectedSongHydrated`; verified by `Tier5HardeningTests.BUG_T5_02_LibraryViewModel_ResetSplitPointDuringSlowHydration_CancelledBySongSwitch_DoesNotOverwriteNewSong` |
| **BUG-T5-03** | `src/HandsFree.Core/Notation/SheetMusicQuantizer.cs` | `RESOLVED` | `ResolveBars` eliminates `(int)` truncation and `long` addition overflow on empty `Bars` + extreme `TotalTicks`, bounding fallback bar generation cleanly at `MaxFallbackBarCount = 100_000`; verified by `Tier5HardeningTests.BUG_T5_03_SheetMusicQuantizer_EmptyBarsWithExtremeTotalTicks_DoesNotOverflowIntCount` (`TotalTicks = 4_200_000_000_000L`) |
| **GAP-T5-04..08** | `PracticeOutputScheduler.cs`, `HandsFree.Core.Tests` | `RESOLVED` | Fixed `StopwatchOutputScheduler` `< 3 ms` final spin (`spin.SpinOnce(sleep1Threshold: -1)`), unified `GC.Collect`/`AppLog`/`WinMM`/alloc-sensitive collections into `WinMmSerialHardware`, added `xunit.runner.json` (`maxParallelThreads: 4`), held outer `WinMmTimerResolutionProvider` scope in `P0_8`/`M1_Fix5` to eliminate `winmm.dll!timeBeginPeriod(1)` cold `0->1` kernel stalls, added `SeekToMs` warmup in `PracticeEngineTests`, and added deterministic Tier 5 tests for `IdleAwareRenderTimer`, `Win32WindowHelper.TrimWorkingSet`, `UiaPeerCleanupHelper.Win32UiaReflection` (`UiaPeerCleanupHelperTests`), `JsonIndexStore.TryProbeStamp`, and `LibraryViewModel` 60 ms `SplitPoint` debounce (`Tier5HardeningTests`, `605/605` parallel & serial pass) |
| **BUG-T5-09** | `PracticeEngine.cs`, `PracticeOutputScheduler.cs`, `MainViewModel.cs` | `RESOLVED` | Eliminated transient `timeBeginPeriod(1)` `1 -> 0 -> 1` churn across `> lookaheadMs` note gaps: `PracticeEngine` now acquires `_timerResolutionProvider.AcquireHighResolution(1)` before sampling `NowTicks` in `Play`/`Restart` (held across `Playing`/`CountingIn`/`WaitingForChord`, released on `Pause`/`Stop`/`CompleteRun`/`CompleteSongNaturally`/`LoadSong`/`Dispose`, preserving `0.0 B` steady-state `Update`); `StopwatchOutputScheduler.WorkerLoop` retains `timerPeriodScope` across `2000 ms` (`TimerResolutionIdleReleaseMs`) idle hysteresis and prewarms on standalone startup (`MainViewModel` uses `CreateWithoutStartupTimerWarmup` to keep idle startup `timeBeginPeriod`-free for `T4_09`/`startup`); verified by `Tier5HardeningTests.BUG_T5_09_SparseNotePlayback_80msLookahead1000msGaps_DispatchesAllNotesOnSchedule`, `Tier5HardeningTests.BUG_T5_09_SchedulerIdleHysteresisAndEngineSessionScope_RetainBrieflyAndReleaseCleanly`, `T1_R3_06` `10/10` consecutive isolated runs, and `HandsFree.E2E.Tests` `246/246` |

