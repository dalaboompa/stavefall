# Stavefall Developer Guide

This guide covers prerequisites, reproducible builds, CI/static quality gates, testing, packaging for `win-x64` and `win-arm64`, diagnostic logging, repository layout, timing/grading internals, and extending `PracticeEngine` with a new practice mode.

---

## 1. Prerequisites & Toolchain Pinning

- **OS:** Windows 10 or Windows 11 (`win-x64` or `win-arm64`)
- **SDK:** [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), pinned via `global.json` (`10.0.404`, `"rollForward": "latestFeature"`, `"allowPrerelease": false`)
- **Shell:** PowerShell 7 (`pwsh`) or Windows PowerShell 5.1

### Automatic `.NET 10 SDK` Discovery (`build.ps1`)
On workstations where system `PATH` only points to older `.NET` runtimes (for example, `C:\Program Files\dotnet`) and `.NET 10` is installed per-user, `build.ps1` automatically resolves a `global.json`-compatible SDK in this order:
1. `dotnet` on `PATH`
2. `%DOTNET_ROOT%\dotnet.exe`
3. `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`
4. `%ProgramFiles%\dotnet\dotnet.exe`
5. `%USERPROFILE%\.dotnet\dotnet.exe`

When invoking `dotnet` manually on such a host, prepend `%LOCALAPPDATA%\Microsoft\dotnet` to `PATH` (or set `DOTNET_ROOT`).

### Static Analysis, Code Style & Version Metadata (`Directory.Build.props`)
`Directory.Build.props` enforces consistent settings across every project in `Stavefall.sln`:
- `<TargetFramework>net10.0</TargetFramework>`, `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`
- `<GenerateDocumentationFile>true</GenerateDocumentationFile>` (all public APIs in `src/` require XML doc comments)
- `<AnalysisMode>Recommended</AnalysisMode>`, `<EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>`, and `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`
- `<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>` for deterministic NuGet restores (during single-RID `--self-contained true` publishes, `NuGetLockFilePath` automatically redirects into `obj/` so RID-specific runtime/Crossgen2 packs do not overwrite committed solution `packages.lock.json` files)
- Release version metadata: `<Version>1.0.0</Version>`, `<AssemblyVersion>1.0.0.0</AssemblyVersion>`, `<FileVersion>1.0.0.0</FileVersion>`, `<InformationalVersion>1.0.0</InformationalVersion>`, `<Product>Stavefall</Product>`

Code formatting and analyzer rules are configured in root `.editorconfig` and verified by `dotnet format Stavefall.sln --verify-no-changes`.

---

## 2. Build, Test, and Publish Commands

### Canonical All-in-One Script (`build.ps1`)

Run from the repository root (`Stavefall`):

```powershell
# Resolve .NET 10 SDK, locked-mode restore, verify win-x64/win-arm64 assets,
# verify formatting, build Release (0W/0E), run Core.Tests, publish hook-free
# single-file zips into dist/, and run host-runnable E2E.Tests
.\build.ps1
```

Useful `build.ps1` switches:
- `-SkipPublish` — Build and test without producing `dist\*.zip` (automatically excludes E2E tests tagged `Category=PublishedArtifacts`).
- `-SkipTests` — Skip both `Stavefall.Core.Tests` and `Stavefall.E2E.Tests`.
- `-SkipE2E` — Skip `Stavefall.E2E.Tests` only.
- `-SkipFormat` — Skip `dotnet format Stavefall.sln --verify-no-changes` (not recommended).
- `-IncludePerformanceTests` — Make `Category=PerformanceTarget` tests blocking (see [Performance targets](#performance-targets)).
- `-SkipPerformanceTests` — Do not run `Category=PerformanceTarget` tests.
- `-IncludeArm64VmTests` — Force-run `Category=Arm64Vm` E2E tests (`T3_R5_04`) even if QEMU/ARM64 VM is not detected.
- `-VerifyArm64` — After publishing, execute `scripts\verify-arm64.ps1` inside a prepared Windows 11 ARM64 QEMU VM and write `dist\arm64_smoke_telemetry.json`.
- `-EnableBenchmarkHook` — Opt-in switch (`-p:EnableBenchmarkHook=true`, default `$false`) for benchmark or ARM64 smoke verification builds only. **Never use for end-user release distribution.**

What `build.ps1` checks automatically:
- **`Verify-ProjectAssets`:** Confirms `Melanchall.DryWetMidi.Nativeless` (`8.0.3`) is used and forbids `Melanchall.DryWetMidi` / `Melanchall.DryWetMidi.Native`; confirms `Stavefall.Core` and `Stavefall.Midi` resolve **0** native assets; confirms `Stavefall.App` resolves only matching-RID native DLLs for both `net10.0/win-x64` and `net10.0/win-arm64` (`av_libglesv2.dll`, `libSkiaSharp.dll`, `libHarfBuzzSharp.dll`).
- **`Assert-NoBenchmarkHook`:** When `-EnableBenchmarkHook` is `$false` (default), scans the compiled `Stavefall.App.dll` to guarantee zero `BenchmarkHook` type metadata or `STAVEFALL_BENCHMARK_*` strings are present in user-facing release archives.
- **Size & Version Gates:** Enforces the `< 80 MB` (`83,886,080` bytes) limit on each published `Stavefall.App.exe` and `Stavefall-{win-x64,win-arm64}.zip`, and verifies non-zero Win32 `FileVersion` metadata.

### Manual `dotnet` Commands

```powershell
# Deterministic locked-mode restore
dotnet restore Stavefall.sln --locked-mode

# Verify code formatting matches .editorconfig
dotnet format Stavefall.sln --verify-no-changes --no-restore

# Build all projects in Stavefall.sln (src/, Core.Tests, E2E.Tests, Benchmarks)
dotnet build Stavefall.sln -c Release --no-restore

# Run Core + Headless UI test suite (tests/Stavefall.Core.Tests)
dotnet test tests/Stavefall.Core.Tests/Stavefall.Core.Tests.csproj -c Release --no-build

# Run host-runnable E2E tests (excludes ARM64 QEMU VM test T3_R5_04 on x64 hosts without QEMU)
dotnet test tests/Stavefall.E2E.Tests/Stavefall.E2E.Tests.csproj -c Release --no-build --filter "Category!=Arm64Vm"

# Run E2E tests without rebuilding dist/*.zip archives
dotnet test tests/Stavefall.E2E.Tests/Stavefall.E2E.Tests.csproj -c Release --no-build --filter "Category!=Arm64Vm&Category!=PublishedArtifacts"

# Run every test project in Stavefall.sln (both Stavefall.Core.Tests and Stavefall.E2E.Tests)
dotnet test Stavefall.sln -c Release --no-build --filter "Category!=Arm64Vm"

# Security audit for known NuGet vulnerabilities (including transitive packages)
dotnet list Stavefall.sln package --vulnerable --include-transitive
```

### Publishing `win-x64` and `win-arm64` Individually

```powershell
# Publish user-facing self-contained single-file win-x64 (BenchmarkHook disabled by default)
dotnet publish src/Stavefall.App/Stavefall.App.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:PublishReadyToRun=true `
  -p:PublishReadyToRunComposite=false `
  -p:PublishTrimmed=false `
  -p:EnableBenchmarkHook=false `
  -p:DebugType=none -p:DebugSymbols=false `
  -p:AllowedReferenceRelatedFileExtensions=none `
  -o dist/publish-win-x64

# Publish user-facing self-contained single-file win-arm64 (BenchmarkHook disabled by default)
dotnet publish src/Stavefall.App/Stavefall.App.csproj `
  -c Release -r win-arm64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:PublishReadyToRun=true `
  -p:PublishReadyToRunComposite=false `
  -p:PublishTrimmed=false `
  -p:EnableBenchmarkHook=false `
  -p:DebugType=none -p:DebugSymbols=false `
  -p:AllowedReferenceRelatedFileExtensions=none `
  -o dist/publish-win-arm64
```

Output release archives created by `build.ps1`:
- `dist\Stavefall-win-x64.zip`
- `dist\Stavefall-win-arm64.zip`

---

## 3. Dependency Reproducibility, `BenchmarkHook`, CI & Local Fixtures

### NuGet Lock Files (`packages.lock.json`) and `xunit` v2 Pinning
- Every project commits a `packages.lock.json` file; `build.ps1` and CI restore with `--locked-mode` for deterministic dependency graphs.
- To update packages intentionally, edit the `.csproj` version, run `dotnet restore Stavefall.sln --force-evaluate`, review the `packages.lock.json` diffs, and update `THIRD_PARTY_NOTICES.md`.
- **`xunit 2.9.3` (`Legacy` deprecation notice):** `dotnet list package --deprecated` reports `xunit 2.9.3` as Legacy (recommending `xunit.v3`). Stavefall intentionally pins `xunit 2.9.3` via `packages.lock.json` because `Avalonia.Headless.XUnit 11.3.12` has an upstream dependency on `xunit.core >= 2.4.0` (xUnit v2) and is not binary-compatible with `xunit.v3`. All runtime and test packages have **0 known CVEs** (`dotnet list Stavefall.sln package --vulnerable --include-transitive`).

### `EnableBenchmarkHook` Build Flag
- `src/Stavefall.App/BenchmarkHook.cs` provides automated startup/scenario telemetry driven by `STAVEFALL_BENCHMARK_*` environment variables for `Stavefall.Benchmarks` and `scripts/verify-arm64.ps1`.
- In `Stavefall.App.csproj`, `<EnableBenchmarkHook>` defaults to `false` in **all** configurations (`Debug` and `Release`). When `false`, `BenchmarkHook.cs` is removed from compilation (`Compile Remove`) and all call sites are `#if STAVEFALL_BENCHMARK_HOOK`-gated out, so user-facing `dist/Stavefall-win-*.zip` binaries contain zero benchmark code and ignore `STAVEFALL_BENCHMARK_*` variables.
- Automated benchmark harnesses and `scripts/verify-arm64.ps1` build an isolated temporary executable with `-p:EnableBenchmarkHook=true`.

### Continuous Integration (`.github/workflows/ci.yml`)
GitHub Actions runs on `windows-latest` for pushes and pull requests to `main`:
1. Installs the `.NET 10 SDK` from `global.json` with NuGet lockfile caching (`**/packages.lock.json`).
2. Restores `Stavefall.sln --locked-mode`.
3. Verifies formatting (`dotnet format Stavefall.sln --verify-no-changes --no-restore`).
4. Builds `Stavefall.sln` in `Release` with `TreatWarningsAsErrors=true`, `AnalysisMode=Recommended`, `EnforceCodeStyleInBuild=true`, and `ContinuousIntegrationBuild=true`.
5. Fails the pipeline if `dotnet list Stavefall.sln package --vulnerable --include-transitive` reports any vulnerability.
6. Runs `Stavefall.Core.Tests`, publishes hook-free `win-x64` & `win-arm64` archives via `./build.ps1 -SkipTests -SkipFormat`, runs `Stavefall.E2E.Tests --filter "Category!=Arm64Vm&Category!=PerformanceTarget"`, and uploads `.trx` test results and both release zips.
7. Runs the `PerformanceTarget` tests in a separate, non-blocking step: a miss shows as a warning on the run.

### Performance targets
Tests that assert wall-clock timing or throughput (frame budgets, scheduler jitter, import speed, memory under load) carry `[Trait("Category", "PerformanceTarget")]`. Their result depends on how busy the machine is, so they do not block a build: `build.ps1` and CI run them after the blocking suites and report a miss as a warning. Deterministic checks (zero allocations, handle counts, bounded waits that only guard against hangs) stay in the blocking suites. Run the targets on an idle machine before a release, and make them blocking with `.\build.ps1 -IncludePerformanceTests` when you want a gate.

### Application Logging & Crash Diagnostics
- **Default log directory:** `%LOCALAPPDATA%\Stavefall\logs\` (or `%STAVEFALL_DATA_DIR%\logs\` when `STAVEFALL_DATA_DIR` is set for isolated testing).
- **Rolling application logs:** `stavefall-YYYYMMDD[.N].log` — structured UTC timestamped lines flushed on each write, rolling at `2 MiB` with the 5 newest files retained (`RollingFileLogSink`). Avalonia `.LogToTrace()` messages are captured via `AppLogTraceListener`.
- **Crash reports:** `crash-YYYYMMDD-HHmmss-fff-<pid>.log` — written by `CrashReporter` on `AppDomain.CurrentDomain.UnhandledException`, `TaskScheduler.UnobservedTaskException`, and `Dispatcher.UIThread.UnhandledException` (retaining the 10 newest reports), recording app version, OS/arch, memory snapshot, and full exception chain after flushing persisted storage.

### ARM64 VM Verification (`scripts/verify-arm64.ps1`)
- `T3_R5_04` (`Category=Arm64Vm`) verifies genuine `win-arm64` execution either natively on an ARM64 Windows machine (launching the hook-free release exe via `LiveProcessProbe`) or on an x64 host via QEMU (`qemu-system-aarch64.exe` + a prepared Windows 11 ARM64 VM in `%STAVEFALL_ARM64_VM_DIR%` or `%LOCALAPPDATA%\Stavefall\arm64-vm` containing `win11-arm64.qcow2`, `vars.qcow2`, and `edk2-aarch64-code.fd`).
- Run `.\build.ps1 -VerifyArm64` (or `.\scripts\verify-arm64.ps1`) on hosts with QEMU + VM image prepared to produce `dist\arm64_smoke_telemetry.json`. On standard x64 hosts without QEMU, `build.ps1` and CI automatically exclude `Category=Arm64Vm` and log the reason.

### Local-Only Developer MIDI Files (`local-fixtures/`)
- Third-party MIDI files used for optional repertoire verification go in `local-fixtures/` (git-ignored, as are root `/*.mid` and `/*.midi` files). They are **never** committed or packaged, because they are not redistributable.
- Tests that use them (`E2ERepoPaths.GetLocalVerificationFilePath`, `MidiFileImporterTests`) skip that part silently when the files are absent, so CI and fresh clones need nothing extra.
- All tracked MIDI fixtures live in `samples/` (3 original, non-copyrighted files: `c_major_scale.mid`, `simple_two_hands.mid`, `tempo_and_meter_changes.mid`) and `benchmarks/generated/`.

---

## 3a. Packaging for the Microsoft Store (MSIX)

Stavefall ships to the Store as an unsigned `.msixbundle` (x64 + ARM64); Microsoft signs it after certification.

1. In Partner Center, reserve the name **Stavefall** (Apps and games > New product > MSIX or PWA app).
2. Open **Product management > Product identity** and copy `Package/Identity/Name`, `Package/Identity/Publisher` and `Package/Properties/PublisherDisplayName` into `packaging/msix/identity.json`; set `isPlaceholder` to `false`.
3. From an elevated PowerShell with the Windows 10/11 SDK installed, run `.\scripts\build-msix.ps1 -ForStore -RunWack`. It publishes each runtime as a folder (not single-file), lays out `AppxManifest.xml` and `packaging/msix/Images`, indexes resources with MakePri, packs and bundles with MakeAppx, then runs the Windows App Certification Kit.
4. Upload `dist\msix\Stavefall_<version>.msixbundle` in the submission's **Packages** step.

To try the package before submitting, run `.\scripts\build-msix.ps1 -SignForLocalTest`, trust the exported `dist\msix\Stavefall-local-test.cer` once under *Local Machine > Trusted People*, and double-click the bundle.

Notes:
- The package version is `<Version>` from `Directory.Build.props` plus `.0`; the Store reserves the fourth field.
- Packaged apps write `%LOCALAPPDATA%\Stavefall` into the package's private `LocalCache`; uninstalling removes it (stated in `docs/privacy.md`).
- Icons and tiles are generated from `branding/*.svg` by `python branding/generate-assets.py` (needs `rsvg-convert` and Pillow); the outputs are committed.
- CI builds an unsigned bundle with the placeholder identity on every push (`msix` job) so packaging breaks are caught early.

---

## 4. Project Layout

```text
Stavefall\
├── Stavefall.sln                      # Includes src/, Core.Tests, E2E.Tests, Benchmarks
├── Directory.Build.props              # net10.0, Analyzers, LockFile, Version 1.0.0, TreatWarningsAsErrors
├── global.json                        # Pins .NET 10 SDK (10.0.404, rollForward: latestFeature)
├── .editorconfig                      # Formatting + Roslyn analyzer configuration
├── .gitignore                         # Excludes bin/, obj/, dist/, TestResults/, *.log, root /*.mid
├── .gitattributes                     # LF/CRLF and binary asset rules
├── .github\workflows\ci.yml           # Windows CI pipeline (format, analyzers, CVE audit, tests, publish)
├── build.ps1                          # Canonical SDK-resolving build, gate, test & publish script
├── LICENSE                            # MIT License
├── CHANGELOG.md                       # Keep a Changelog release notes
├── README.md
├── THIRD_PARTY_NOTICES.md
├── docs\
│   ├── images\                        # Rendered application screenshots
│   ├── USER_GUIDE.md
│   ├── ARCHITECTURE.md
│   └── DEVELOPER_GUIDE.md
├── scripts\
│   └── verify-arm64.ps1               # Optional QEMU Windows 11 ARM64 VM smoke runner
├── samples\                           # Self-generated non-copyrighted test/demo MIDI files
│   ├── c_major_scale.mid
│   ├── simple_two_hands.mid
│   └── tempo_and_meter_changes.mid
├── benchmarks\
│   └── Stavefall.Benchmarks\          # Performance & memory benchmark harness
├── src\
│   ├── Stavefall.Core\                # Pure UI-free, P/Invoke-free domain, MIDI import, engine, notation, storage
│   │   ├── Diagnostics\               # AppLog, ILogSink
│   │   ├── Engine\                    # PracticeEngine, PracticeOutputScheduler, PracticeRenderSnapshot, NoteGrader, HandSplitter, SectionLoop, SpeedTrainer, MetronomeScheduler
│   │   ├── Midi\                      # IMidiInput, IMidiOutput, MidiFileImporter, MidiImportLimits, MidiInputEvent, MidiInputQueue, LatencyCalibrator
│   │   ├── Models\                    # SongModel, SongNote, SongTrack, BarMarker, Tempo/Time/Key changes, enums, PracticeRunResult
│   │   ├── Notation\                  # SheetMusicQuantizer, QuantizedScore, QuantizedMeasure, QuantizationGrid
│   │   ├── Practice\                  # ITimerResolutionProvider, NullTimerResolutionProvider
│   │   ├── Storage\                   # AtomicFileHelper, StoragePathCoordinator, StoragePathResolver, LibraryService, RunHistoryStore, SettingsStore
│   │   └── Timing\                    # IPracticeClock, StopwatchClock
│   ├── Stavefall.Midi\                # Windows MIDI I/O, WinMM timer resolution & QWERTY fallback
│   │   ├── Interop\                   # WinMmInterop (winmm.dll P/Invoke, UTF-16 structs, pointer-width handles), ReentrantSpinGate
│   │   ├── Devices\                   # WinMmMidiInput, WinMmMidiOutput, MidiDeviceManager, KeyboardMidiMapper, MidiBackendInfo
│   │   └── WinMmTimerResolutionProvider.cs
│   └── Stavefall.App\                 # Avalonia Fluent UI + zero-alloc Skia controls + observability
│       ├── Assets\Fonts\Bravura.otf   # Bundled SMuFL music font (SIL OFL 1.1)
│       ├── Audio\                     # IMetronomeClickPlayer, WinMmWaveClickPlayer, NullMetronomeClickPlayer
│       ├── Controls\                  # FallingNotesControl, SheetMusicControl, TopTimelineControl, AccuracyChartControl
│       ├── Diagnostics\               # AppDiagnostics, RollingFileLogSink, AppLogTraceListener, CrashReporter, AppVersionInfo
│       ├── Input\                     # KeyboardInputRouter, TouchKeyboardService, UiaAccessibilityHelper, UiaPeerCleanupHelper
│       ├── ViewModels\                # MainViewModel, LibraryViewModel, PracticeViewModel, ProgressViewModel, SettingsViewModel, CalibrationViewModel, PostRunSummaryViewModel
│       └── Views\                     # MainWindow + XAML views and modal overlays
└── tests\
    ├── Stavefall.Core.Tests\          # xUnit unit, WinMM smoke, reliability, and Avalonia.Headless.XUnit UI tests
    └── Stavefall.E2E.Tests\           # 4-tier opaque-box E2E test suite (included in Stavefall.sln)
```

---

## 5. How Timing and Grading Work

1. **Callback Timestamping (`WinMmMidiInput` / `KeyboardMidiMapper`):**  
   When a hardware MIDI message arrives in `WinMmMidiInput.OnMidiInMessage`, the very first action on the native WinMM callback thread is capturing `StopwatchClock.NowTicks` (`Stopwatch.GetTimestamp()`). `MidiInputEvent.TryFromRawMessage` ignores system real-time bytes (`0xF0..0xFF`, e.g., Active Sensing `0xFE`), normalizes `NoteOn(vel=0)` to `NoteOff`, and raises `MessageReceived` into `MidiInputQueue.Enqueue(...)`. `KeyboardMidiMapper` follows the exact same timestamp-and-enqueue path.

2. **Thread-Safe Lock-Free/Bounded Handoff (`MidiInputQueue`):**  
   `MidiInputQueue` stores up to `4096` `MidiInputEvent` structs in a pre-allocated ring buffer, tracking CC 64 sustain state and a `ResetSequence` counter so `Clear()` never races with `DrainTo(_drainBuffer, out resetSequence, out isSustainPressed)`.

3. **Anchor-Preserving Engine Clock (`PracticeEngine.Update`):**  
   `MainWindow.OnAnimationFrame` calls `MainViewModel.StepFrame(_clock.NowTicks)` only when `ShouldContinueRendering()` is `true` (idle state stops requesting frames for ~0% idle CPU). Inside `PracticeEngine.Update(long nowTicks)`:
   - Song time advances from an explicit anchor:  
     `songTimeMs = _anchorSongMs + _clock.TicksToMilliseconds(nowTicks - _anchorTicks) * _tempoScale`.
   - Changing tempo via `SetTempoPercent` re-anchors `_anchorSongMs` and `_anchorTicks` at `nowTicks` so the playhead never jumps forward or backward.
   - Events drained from `MidiInputQueue` are sorted by `TimestampTicks` and processed chronologically against their exact arrival tick rather than the UI frame tick.
   - Scheduled accompaniment and metronome MIDI outputs run on `StopwatchOutputScheduler`, which requests high-resolution OS timer periods through `ITimerResolutionProvider` (backed by `WinMmTimerResolutionProvider` on Windows).

4. **Latency-Compensated Grading (`NoteGrader`):**  
   For each incoming `NoteOn` in `PlayAlong` mode, `NoteGrader` computes the target note's real-millisecond time relative to the anchor (`targetRealMs = (note.StartTimeMs - anchorSongMs) / tempoScale`) and subtracts the user's calibrated `GradingWindows.LatencyOffsetMs`:
   ```text
   deltaRealMs = (inputRealMs - LatencyOffsetMs) - targetRealMs
   ```
   The nearest pending active-hand note of the matching pitch within `OkMs` (default `±150 ms`) is graded `Perfect` (`±50 ms`), `Good` (`±100 ms`), or `OK` (`±150 ms`). If no matching pending note exists, `RecordWrongNoteAt` increments `WrongNoteCount`, resets `Combo`, and records a `WrongNoteMarker` without stopping playback. Any unhit pending note whose `deltaRealMs > OkMs` expires via `TryExpireNextMissedNote` as `NoteGrade.Miss`.

5. **Zero-Allocation Snapshot & Rendering (`PracticeRenderSnapshot`):**  
   `PracticeEngine` writes all state (playhead, active input/output keys, Wait targets, hit/miss flashes, note grades, hand assignments, wrong-note markers) into pre-allocated arrays inside `PracticeRenderSnapshot`. Skia controls (`FallingNotesControl`, `SheetMusicControl`, `TopTimelineControl`) reuse a single `ICustomDrawOperation` and pre-cached `SKPaint`/`SKFont`/`SKTextBlob` resources to render directly via `ISkiaSharpApiLeaseFeature`.

---

## 6. How to Add a New Practice Mode

Follow these steps to add a new mode (for example, `PracticeMode.TempoRamp` or `PracticeMode.Flashcard`) while keeping `Stavefall.Core` UI-free and zero-allocation:

1. **Extend the `PracticeMode` enum** (`src/Stavefall.Core/Models/PracticeMode.cs`):
   Add the new enum value with XML doc comments. Keep existing integer values unchanged so persisted `runs.json` entries remain backward-compatible.

2. **Update hand auto-play rules** (`src/Stavefall.Core/Engine/HandSplitter.cs`):
   Update `HandSplitter.ShouldAutoPlay(...)` to specify whether active-hand or inactive-hand notes should auto-play via `IMidiOutput` in your new mode.

3. **Implement engine behavior** (`src/Stavefall.Core/Engine/PracticeEngine.cs`):
   - Handle transitions into/out of the new mode in `SetMode(PracticeMode)`.
   - Add mode-specific input, grading, or playhead rules in `ProcessCountInPhase`, `ProcessActivePlaybackPhase`, `StepAudioAndGradingTo`, `HandleLoopWrap`, and `CompleteSongNaturally`.
   - Decide in `BuildAndPersistRunResult` / `PersistRunResult` whether runs in the new mode should be recorded to `RunHistoryStore` and `LibraryService`.
   - Update `PracticeRenderSnapshot` (`src/Stavefall.Core/Engine/PracticeRenderSnapshot.cs`) if the mode exposes new HUD or visual overlay state (using primitive fields or pre-allocated arrays—never per-frame allocations).

4. **Expose the mode in the UI** (`src/Stavefall.App`):
   - Add the new value to `PracticeViewModel.AvailableModes` (`src/Stavefall.App/ViewModels/PracticeViewModel.cs`) and update `SyncFromSnapshot` (for example `IsGradedMode` / `AccuracyText` behavior).
   - If needed, add mode-specific visual cues or HUD elements in `PracticeView.axaml`, `FallingNotesControl.cs`, or `SheetMusicControl.cs`.
   - Update `ProgressRunItemViewModel` / `PostRunSummaryViewModel` only if special formatting is required.

5. **Add unit and E2E tests** (`tests/Stavefall.Core.Tests` & `tests/Stavefall.E2E.Tests`):
   - Write deterministic tests in `tests/Stavefall.Core.Tests/PracticeEngineTests.cs` using a fake `IPracticeClock`, `MidiInputQueue`, and mock `IMidiOutput` (no hardware piano required).
   - Add integration/UI assertions verifying mode switching via `PracticeViewModel` and `MainWindow` headless rendering.
   - Run `.\build.ps1 -SkipPublish` (or full `.\build.ps1`) to verify formatting, `AnalysisMode=Recommended` zero-warning compliance, and 100% passing unit & E2E tests.
