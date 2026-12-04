# Changelog

All notable changes to **Stavefall** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0] - Unreleased

First public release, for the Microsoft Store and GitHub. Replace "Unreleased" with the date when tagging `v1.0.0`.

### Added
- **Practice:** offline Windows app (`win-x64`, `win-arm64`) for class-compliant USB MIDI keyboards and digital pianos. Any keyboard connects automatically on first launch; the last device used is remembered. `Listen`, `PlayAlong` and `Wait` modes (new users start in Wait), right / left / both hands with optional auto-play of the other hand, tempo 25–150 %, bar loops, Speed Trainer, count-in, metronome (MIDI or low-latency WinMM click) and optional latency calibration.
- **Views:** falling notes onto an 88-key keyboard, Bravura grand-staff sheet music, split view, a song timeline, and Perfect / Good / OK / Miss grading with combo and accuracy. Every colour cue also has a shape (WCAG 1.4.1): crosses for misses and wrong keys, a ring for the key to play next in Wait mode, a dot for held chord keys, and a slashed ring for missed noteheads.
- **Songs:** eight graded starter songs (Mary Had a Little Lamb to the opening of Für Elise; public-domain melodies arranged for Stavefall, see `src/Stavefall.App/Assets/StarterSongs/README.md`) added once to an empty library. SMF Type 0 / Type 1 import with automatic track-to-hand assignment, a single-track pitch split, drum-channel exclusion and resource limits (`MidiImportLimits`, `MidiStructurePrescanner`).
- **Progress:** every run is saved with accuracy, grade counts and the bars with most mistakes; Progress page with personal bests and an accuracy chart; **Export CSV...** of all runs; **Settings > About > Back up my data...** writes songs, history and settings to one `.zip` with restore instructions.
- **PC Piano:** two octaves on the computer keyboard, mapped by physical key position so AZERTY, QWERTZ and other layouts play the same notes.
- **Accessibility and display:** light, dark and Windows contrast themes (chrome and canvases switch to the system colours); **Settings > Display > Text size** follows the Windows text size or 100 / 125 / 150 %, scaling the whole window; canvas text on the Fluent type ramp (12 px, 10 px floor); a beginner Practice toolbar with an **Options** toggle (essentials and options flow in one panel; combo and accuracy sit in the song header; on short windows the toolbar caps at three lines and scrolls, so the canvases keep their room); keyboard shortcuts, screen-reader names and touch support.
- **About and support:** version, privacy policy and support pages (`docs/privacy.md`, `docs/support.md` on GitHub Pages), log folder, third-party licence notices (embedded and shipped beside the executable with `LICENSE.txt`), and a one-time notice after a crash.
- **Diagnostics:** `AppLog` / `ILogSink`, `RollingFileLogSink` (`%LOCALAPPDATA%\Stavefall\logs`, 2 MiB rotation, 5 files) and `CrashReporter` (`crash-*.log`, flushes persisted state before exit). Stavefall never connects to the internet.
- **Packaging and release:** app icon and full MSIX tile set (`branding/`), MSIX manifest (full trust, no other capabilities), `packaging/msix/identity.json`, `scripts/build-msix.ps1` (MakePri, MakeAppx bundle, local-test signing, WACK), Store listing text (`docs/STORE_LISTING.md`) and a `StoreScreenshots` test category that renders the Store screenshots.
- **Engineering:** `global.json`, locked NuGet restore, `AnalysisMode=Recommended` with warnings as errors, `dotnet format` gate, `build.ps1`, CI on `windows-latest` (tests and MSIX bundle), `ITimerResolutionProvider` so `Stavefall.Core` has no P/Invoke, and `EnableBenchmarkHook` compiled out of release builds.

### Fixed before release
- WinMM open / close / dispose races and handle leaks (`ReentrantSpinGate`).
- Settings and run history survive transient file locks; pending writes are flushed on shutdown and before crash exit.
- Output scheduler CPU spin on repeated failures; `PracticeEngine` disposal.
- Avalonia 11.3.12 automation peer clean-up (`UiaPeerCleanupHelper`) and falling-notes touch state under `_drawSync`.
- No hard GC heap cap (`ConserveMemory = 9` only): a cap turned allocation spikes into crashes.
- The keyboard focus ring did not show: it sat outside the control and was clipped to it. It is now the Windows 11 two-tone ring, unclipped, on every focusable control.
