# Changelog

All notable changes to **Stavefall** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.1.1] - 2026-12-09

Visual branding and Store asset refresh for **Stavefall** on **WinUI 3 & Fluent 2** (`win-x64` and `win-arm64`).

### Added
- **Redesigned Fluent 2 App Icon & MSIX Asset Set:** Replaced the legacy plated app icon with an original unplated Fluent 2 *Layered Falling-Note Keybed* icon authored across 4 SVG masters (`branding/stavefall*.svg`, including light/dark unplated themes and simplified `<= 32 px` small-scale geometry), regenerated the 9-frame PNG-compressed `stavefall.ico` and `stavefall-256.png`, and regenerated all 78 MSIX visual tile, targetsize, and splash-screen assets.
- **High-Resolution Microsoft Store Promotional Art:** Added `branding/store/` promotional assets (`StoreTileIcon_300x300.png`, `BoxArt_2160x2160.png`, `PosterArt_1440x2160.png`, `SuperHeroArt_3840x2160.png`, `TitledHeroArt_1920x1080.png`, and `PromoSquare_1080x1080.png`) plus automated verification (`scripts/verify-branding-assets.py` and `BrandingAssetsTests`).
- **Localized 8-Language Store Showcase Pipeline:** Added native DirectWrite localized Store showcase capture and validation across all 8 supported languages (`en-US`, `zh-CN`, `ja-JP`, `ko-KR`, `es-ES`, `fr-FR`, `de-DE`, and `ar-SA` RTL).

## [1.1.0] - 2026-12-07

Feature and polish update for **Stavefall** on **WinUI 3 & Fluent 2** (`win-x64` and `win-arm64`).

### Added
- **Play-Mode Start Readiness:** Added configurable Play Along start readiness in **Settings** (`PlayModeStartReadiness`): **Wait for first key** (new default — playback waits at the opening note/chord until you play the expected key(s)) or **Ready countdown** (configurable `0–10 s`, defaulting to `3 s`), applied on both initial start and resume from pause with live status pills, zero-allocation Skia canvas overlays, UIA announcements, and full 8-language localization.
- **Mid-Song Pause Rewind:** Pausing mid-song in Play Along now automatically rewinds playback to the chord-start onset of the last active-hand note at or immediately before the pause point, resetting grader and cursor state so any missed keys there can be played cleanly on resume.
- **Optimized Song Library Search & Sort:** Added real-time token-AND search filtering across song titles and filenames (`ReadOnlySpan<char>`, zero per-keystroke allocations), 8 deterministic persisted sort orders (**Default**, **Title A–Z / Z–A**, **Recently practiced**, **Best score**, **Duration shortest / longest**, **Recently added**), `Escape`-to-clear, minimal-diff `BatchObservableCollection.SyncTo` updates, and full localization / RTL / UIA support.
- **8-Language Native Localization & MSIX Package Declaration:** Added complete `.resx` UI translations (239 verified keys each) for **Chinese (Simplified `zh-CN`)**, **Japanese (`ja-JP`)**, **Korean (`ko-KR`)**, **Spanish (`es-ES`)**, **French (`fr-FR`)**, and **German (`de-DE`)** alongside **English (`en-US`)** and **Arabic (`ar-SA`, RTL)**, with automatic regional culture fallback (`es-MX`, `fr-CA`, `de-AT`, `zh-SG`, `ar-EG`, etc.) and all 8 `<Resource Language="..." />` entries declared in `packaging/msix/AppxManifest.xml`.

### Fixed
- **Sheet Music Measure Transitions & Engraving:** Eliminated the playhead and scrolling-camera jump at measure boundaries with continuous (`C0`) playhead/camera interpolation centered on every note onset, moved vertical barlines to frame-time pixel-snapped rendering, computed per-measure widths from actual glyph/label extents, staggered dense chord note-name labels with zero steady-state allocations, added flat-key note labels, and fixed left grand-staff brace clipping and sticky header metrics.
- **Song Library Layout Polish:** Aligned the `"Song Library"` title flush with song cards (and top-aligned the first card with the song inspector) and removed the redundant subtitle and `"SELECTED PIECE"` label.

## [1.0.0] - 2026-12-06

First public `1.0.0` release of **Stavefall** on **WinUI 3 & Fluent 2** for Windows 10/11 (`win-x64` and `win-arm64`), targeting both the Microsoft Store (MSIX) and standalone self-contained releases.

### Added
- **WinUI 3 & Fluent 2 Shell:** Migrated the desktop UI to WinUI 3 (`Microsoft.WindowsAppSDK 1.7.260224002`) with a `MicaBackdrop`, extended title bar with compact MIDI/Audio flyout, left icon-rail `NavigationView` (**Library**, **Practice**, **Progress**, **Shortcuts (F1)**, **Settings**), Fluent 2 Light/Dark/HighContrast theme dictionaries, Windows text scaling, and `SkiaSharp.Views.WinUI` (XAML-synchronized `SKXamlCanvas` by default with opt-in `SKSwapChainPanel` GPU mode) synchronized to VSync via `CompositionTarget.Rendering`.
- **Built-In Piano Sound Engine & Sustain Pipeline:** Added a pure-managed, low-latency `BuiltInPianoSynth` (`MidiOutputMode.BuiltInPiano`, new default) with shared WASAPI (`waveOut` and headless-safe null sink fallbacks) audio output, MIDI-thru with hardware echo suppression, automatic fallback when external MIDI output is disconnected, and end-to-end MIDI CC64 sustain pedal parsing, playback, and reset on stop/pause/seek.
- **MusicXML Import & Fingering Rendering:** Added `MusicXmlImporter` supporting `.musicxml`, compressed `.mxl`, and MusicXML `.xml` files with `<divisions>`, tempo, time/key signatures, clefs/grand-staff mapping, ties, and `<fingering>` (`1–5`) metadata rendered directly on grand-staff sheet music.
- **48-Piece Graded Starter Repertoire:** Expanded the bundled public-domain starter library from 8 to 48 graded pieces across Beginner (12), Elementary (12), Intermediate (12), and Advanced (12) tiers with separated right-hand and left-hand parts.
- **MSIX File Associations, CLI Open & In-App Restore:** Added `.mid`, `.midi`, `.musicxml`, and `.mxl` MSIX file type associations and command-line/file-activation open support; added `DataExport.RestoreDataBackup` with an in-app **Restore Backup** confirmation/file-picker flow executed off the UI thread with path-traversal and size bounds; added **Privacy Policy**, **Help & Support**, and **GitHub Repository** links under **Settings > About Stavefall**; added physical `LocalCache\Local\Stavefall\logs` resolution for **Open Logs** on packaged MSIX builds.
- **Pedagogy & Loop Improvements:** Added **"Loop this bar"** (`LoopWorstBarButton`) on `PostRunSummaryView` to immediately loop the highest-mistake bar; added minor-key harmonic/melodic enharmonic spelling in `SheetMusicQuantizer` and full key-signature cancellation naturals in `SheetMusicControl`.
- **WinRT BLE & Multi-Client MIDI:** Added `IMidiDeviceBackend` abstraction in `Stavefall.Midi` with `WinRtMidiBackend` (`Windows.Devices.Midi`) in `Stavefall.App` for Bluetooth LE (BLE) MIDI and multi-client port sharing alongside `WinMmMidiBackend`.
- **Localization & RTL Layout:** Added `.resx`-based UI localization (`Strings.resx` and `Strings.ar-SA.resx`), culture-aware number/date formatting, and Right-to-Left (`FlowDirection.RightToLeft`) layout support.
- **Accessibility & UIA:** Added custom `AutomationPeer` implementations on `FallingNotesControl`, `SheetMusicControl`, `TopTimelineControl`, and `AccuracyChartControl`; enforced WCAG AA `4.5:1` contrast on sheet-music 10px pitch labels across themes; added unique per-song `AutomationProperties.Name` on Library row Play buttons and `LiveSetting` announcements.
- **Engineering & Release Packaging:** Single-PRI `MakePri` MSIX packaging (`scripts/build-msix.ps1`) with `resfiles` image indexing (`makepri.exe dump` URI verification), unreferenced `.winmd` stripping, full WACK validation (`appcert.exe`), NuGet `Microsoft.Windows.SDK.BuildTools` fallback, `Verify-ProjectAssets`, `Assert-NoBenchmarkHook`, `-p:AllowedReferenceRelatedFileExtensions=none`, and payload size gates; removed `Melanchall.DryWetMidi.Nativeless` from runtime `Core`/`App`/`Midi` binaries (test/benchmark only).

### Fixed
- **Wait Mode & Grading Accuracy:** Accepted anticipated notes pressed shortly before onset while rejecting stale held notes on repeated pitches; enforced simultaneous chord holding on `NoteOff` during Wait; prevented wrong-note penalties when re-striking already-satisfied Wait chord notes; fixed `NoteGrader` repeated-note stealing, slightly-late double penalties, and PlayAlong unison misses.
- **MIDI Compatibility & Hotplug:** Removed hardcoded `FP-10` / `Roland` selection preference for neutral device discovery; added virtual/loopback port filtering (`loopMIDI`, `LoopBe`, etc.); replaced single `250 ms` hotplug debounce with staged `250 ms` → `1000 ms` → `2500 ms` retries.
- **Rendering & Memory Performance:** Bounded `SheetMusicControl` chunk cache to `48` chunks with distance-based LRU eviction and precomputed `FallingNotesControl` label widths (`LabelTierWidths`) to avoid mid-session UI-thread Gen2 GC stalls.
- **Keyboard & Modal Accessibility:** Fixed `CalibrationDialog` active-calibration `Space` focus trap (`TapBeatButton` vs restart) and routed `PageUp`/`PageDown`/`Up`/`Down` keyboard scrolling inside modal overlays.
- **Core Stability, Storage & Diagnostics:** Added `Flush(flushToDisk: true)` in `AtomicFileHelper`; fixed `StoragePathCoordinator` re-entrant `Flush()` deadlock; fixed `RunHistoryStore` query/snapshot/delete/deduplication edge cases; added strict UTF-8 with Latin-1 fallback for MIDI metadata (*Für Elise*) and EOF `NoteOff` synthesis for unclosed notes; fixed `SongModel.TickToTimeMs` initial tempo integration when first tempo change has `Tick > 0`; handled faults in `PracticeViewModel.RecomputeCurrentScoreAsync`; fixed `CtsSlot` disposal race; moved `RollingFileLogSink` disk writes off caller locks onto an async channel with bounded `CrashReporter` crash flush; gated `StarterSongsOffered` on successful import; and ensured `PracticeEngine.SilenceOutputNotes` / `Stop()` sends per-note `NoteOff` and resets sustain/highlight state.
- **WACK Certification & MSIX Packaging:** Fixed WACK Test 45 (`App resources`) by preserving `/Files/Images/*.png` URIs via `resfiles` PRI indexing, fixed Test 58 (`General metadata correctness`) by stripping 43 unreferenced Windows App SDK `.winmd` files prior to packing, eliminated `Stavefall.Core.dll` from Test 88 (`Blocked executables`) by renaming an async cancellation registration variable in `StoragePathCoordinator`, and fixed `scripts/build-msix.ps1 -RunWack` to clean pre-existing `wack-report.xml` files before invoking `appcert.exe test`.
- **Legacy Hygiene:** Removed tracked legacy audit and benchmark baseline reports.
