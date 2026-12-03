# Changelog

All notable changes to **Stavefall** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- `docs/STORE_LISTING.md`: Microsoft Store listing text, features, search terms, IARC answers and screenshot captions; a `StoreScreenshots` test category renders the five 1920 x 1080 Store screenshots from the real UI.
- Eight graded starter songs (Mary Had a Little Lamb to the opening of Für Elise), arranged for Stavefall from public-domain melodies with the tune in the right hand and a slow left hand, are added to an empty library on first launch. Songs the user deletes do not come back (`starterSongsOffered` in `settings.json`). Sources are listed in `src/Stavefall.App/Assets/StarterSongs/README.md`; `scripts/make_starter_songs.py` generates the files.
- **Settings > About > Back up my data...** writes the library, practice history and settings to one `.zip` with restore instructions (`README.txt`); temporary and quarantined files are left out.
- **Progress > Export CSV...** saves every practice run as CSV (UTF-8 with BOM, invariant numbers, UTC timestamps; titles that look like formulas are neutralised).
- After a crash, the Library page shows a one-time notice on the next launch pointing to the crash report.
- Windows contrast themes: when Windows reports a contrast theme, the window chrome, the stock Fluent controls and all four canvases (falling notes, keyboard, sheet music, timeline, accuracy chart) switch to its system colours, and switch back when it is turned off. Piano keys keep their real-world shading (white keys take the lighter system colour); right and left hands use the two accent system colours. Settings shows a notice while a contrast theme overrides Theme and Hand Colors.
- **Settings > Display > Text size**: follows the Windows text size setting by default, or 100 %, 125 % or 150 %. The whole window scales, canvases included, capped so the layout never drops below the window's minimum size (`textScalePercent` in `settings.json`).
- MSIX packaging for the Microsoft Store: `packaging/msix/AppxManifest.xml` (full trust, no other capabilities), `identity.json` for the Partner Center identity, and `scripts/build-msix.ps1` (folder publish, MakePri, MakeAppx bundle, optional local-test signing and WACK). CI builds the bundle on every push.
- Stavefall app icon (note dropping onto a staff): exe and window icon, navigation brand, and the full MSIX tile/logo set, generated from `branding/*.svg` by `branding/generate-assets.py`.
- **Settings > About**: version, links to the privacy policy and support page (GitHub Pages, `docs/privacy.md`, `docs/support.md`), "Open log folder", and the third-party licence notices (embedded in the app and shipped beside the executable with `LICENSE.txt`).
- Practice toolbar **Options** toggle: the toolbar shows only Play/Restart/Stop, Mode, Hand, Tempo and View until the learner opens Options (loop, Speed Trainer, count-in, metronome, auto-play, note names, fall speed, sheet grid). The choice is remembered.

### Fixed
- Split view showed "Waiting for chord..." twice (on the sheet and on the falling notes); it now appears once, on the falling notes.
- Grading feedback no longer relies on colour alone (WCAG 1.4.1): missed falling blocks and wrong keys show a cross, keys to play in Wait mode show a ring and held chord keys a dot, and missed noteheads on the staff show a slashed ring. Helps players with red-green colour vision deficiency.
- PC Piano maps keys by physical position, so AZERTY, QWERTZ and other layouts play the same notes as QWERTY (previously letters moved, and on AZERTY some note keys changed the tempo instead).

### Changed
- Canvas text follows the Fluent type ramp: key labels, bar numbers and timeline labels at 12 px; note names on narrow keys and short blocks fall back to 10 px (Caption 2), and sheet-music note names grow from 8.5 to 10 px. Every key or block of the same width now shows the same label size.
- Latency calibration is presented as optional: the Quick Start no longer tells everyone to calibrate, and Settings and the calibration dialog explain when it helps (the tap-along offset also absorbs the player's own timing, which misleads beginners).
- New users start in **Wait** mode; the last practice mode is remembered (`practiceMode` in `settings.json`).
- Any class-compliant USB MIDI keyboard connects automatically on first launch (previously only devices named FP-10 or Roland). The user's saved device now takes priority over Roland name matches.
- Wider fall-speed slider (120 px), clearer labels ("Loop bars", "Speed Trainer from / goal", "Sheet grid"), combo and accuracy stacked in one compact card, and the sustain badge moved into the timeline header so it never reflows the toolbar.
- Renamed the product from HandsFree to **Stavefall** (solution, projects, namespaces, data folder `%LOCALAPPDATA%\Stavefall`, `STAVEFALL_*` environment variables).
- Removed the `System.GC.HeapHardLimit` cap (128 MiB); `ConserveMemory = 9` remains. A hard cap turned allocation spikes into session-ending crashes.

## [1.0.0] - 2026-11-29

### Added
- **Core Piano Practice Platform (`Stavefall.Core`, `Stavefall.Midi`, `Stavefall.App`):**
  - Offline Windows desktop application (`win-x64` and `win-arm64`) supporting class-compliant USB MIDI digital pianos (auto-prioritizing Roland FP-10 / Roland devices) and built-in QWERTY **PC Piano** fallback.
  - Standard MIDI File (SMF Type 0 / Type 1) importer via pure-managed `Melanchall.DryWetMidi.Nativeless` (`8.0.3`), automatic track-to-hand assignment, customizable single-track pitch split, and channel-10 drum exclusion.
  - Practice engine with `Listen`, `PlayAlong`, and `Wait` modes, section looping, Speed Trainer, count-in, metronome (MIDI + low-latency WinMM PCM click), and latency calibration.
  - Zero-allocation Skia rendering for Falling Notes, Bravura SMuFL grand-staff Sheet Music, Split View, Top Timeline, and Progress accuracy charts.
- **Production Observability & Crash Diagnostics:**
  - Lightweight, fail-safe `AppLog` / `ILogSink` facade in `Stavefall.Core.Diagnostics`.
  - `RollingFileLogSink` (`%LOCALAPPDATA%\Stavefall\logs\stavefall-YYYYMMDD[.N].log`, 2 MiB rotation, 5-file retention, respecting `STAVEFALL_DATA_DIR`) and `AppLogTraceListener` capturing Avalonia `.LogToTrace()` output in `WinExe`.
  - `CrashReporter` wired to `AppDomain.CurrentDomain.UnhandledException`, `TaskScheduler.UnobservedTaskException`, and `Dispatcher.UIThread.UnhandledException`, writing structured crash reports (`crash-*.log`) and flushing persisted state before termination.
- **MIDI Import Resource Bounds:**
  - `MidiImportLimits` (default `2 MiB` max file size, `250,000` max track events, `100,000` max playable notes, `256` max tracks) and allocation-free `MidiStructurePrescanner` rejecting pathological MIDI inputs cleanly before unbounded heap allocation.
- **Layered Timer Resolution Abstraction:**
  - `ITimerResolutionProvider` and `NullTimerResolutionProvider` in `Stavefall.Core.Practice`, implemented by `WinMmTimerResolutionProvider` in `Stavefall.Midi` so `Stavefall.Core` contains zero native P/Invoke calls.
- **Reproducibility, CI/CD & Release Metadata:**
  - `global.json` pinning `.NET 10 SDK` (`10.0.404`, `rollForward: latestFeature`), deterministic NuGet `packages.lock.json` lockfiles (`RestorePackagesWithLockFile=true`), `.gitignore`, `.gitattributes`, `.editorconfig`, `.github/workflows/ci.yml` (`windows-latest`), root `LICENSE` (MIT), and assembly/product version metadata (`1.0.0`).
  - Added `tests/Stavefall.E2E.Tests` to `Stavefall.sln` and tagged environment-dependent E2E tests with `Category=Arm64Vm` and `Category=PublishedArtifacts`.

### Changed
- **Release Binary Hygiene (`EnableBenchmarkHook`):** Gated `BenchmarkHook.cs` behind opt-in `-p:EnableBenchmarkHook=true` (`STAVEFALL_BENCHMARK_HOOK`). User-facing `dist/Stavefall-win-{x64,arm64}.zip` releases compile out `BenchmarkHook.cs` completely and ignore `STAVEFALL_BENCHMARK_*` environment variables, verified automatically by `build.ps1`.
- **Memory & Concurrency Hardening:** Raised `System.GC.HeapHardLimit` from 48 MiB to 128 MiB (`134217728` bytes, `ConserveMemory=9`), bounded `LibraryService.ImportFiles` concurrency to prevent batch import OOMs, and removed repeated blocking UI-thread Gen-2 GC compactions on modal close in `MainWindow`.
- **Static Quality Gates:** Enabled `<AnalysisMode>Recommended</AnalysisMode>` and `<EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>` across `Stavefall.sln` with `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` and `dotnet format Stavefall.sln --verify-no-changes`.
- **Canonical Build Script (`build.ps1`):** Added automatic `.NET 10 SDK` discovery (`PATH`, `DOTNET_ROOT`, `%LOCALAPPDATA%\Microsoft\dotnet`), locked-mode NuGet restore, formatting check, `Core.Tests` + `E2E.Tests` execution, opt-in `-EnableBenchmarkHook`, `Assert-NoBenchmarkHook`, and assembly version verification.

### Fixed
- **WinMM Concurrent Open/Close/Dispose Handle Leak (`T2_R4_01`):** Replaced kernel-event-allocating `lock (_lifecycleLock)` in `WinMmMidiInput` and `WinMmMidiOutput` with zero-kernel-handle `ReentrantSpinGate`, moved `BestEffortCloseHandle` outside `_stateLock`, and closed open/dispose race windows.
- **Data Durability Under Transient File Locks:** Fixed `SettingsStore` so transient read locks retry with backoff and never overwrite existing `settings.json` with factory defaults; fixed `RunHistoryStore` dropped runs under transient locks; added synchronous bounded `Flush()` on shutdown (`MainViewModel.Dispose`); replaced silent `catch` blocks with structured `AppLog` diagnostics.
- **Output Scheduler & Engine Lifecycle:** Removed `winmm.dll` P/Invoke from `PracticeOutputScheduler`, replaced bare-catch CPU spin in `StopwatchOutputScheduler.WorkerLoop` with throttled logging and bounded backoff, made `_wakeSignal` disposal safe against active slow callbacks, and implemented `IDisposable` on `PracticeEngine`.
- **UI & Accessibility Reliability:** Fixed Avalonia `11.3.12` nested reflection lookup for `ComboBoxAutomationPeer+UnrealizedSelectionPeer` in `UiaPeerCleanupHelper`, synchronized `FallingNotesControl` touch/layout render state under `_drawSync`, and resolved all `AnalysisMode=Recommended` (`CA*`) warnings and `dotnet format` whitespace issues.
