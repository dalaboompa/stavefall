<div align="center">

[![CI][ci_shield]][ci_url]
[![GitHub Release][release_shield]][release_url]
[![Platform][platform_shield]][store_url]
[![Languages][languages_shield]](#languages)
[![License][license_shield]][license_url]

<br />

<a href="https://apps.microsoft.com/detail/9n5lgzgv27b6">
  <img src="src/Stavefall.App/Assets/stavefall-256.png" alt="Stavefall App Icon" width="120" height="120" />
</a>

<h1 align="center">Stavefall</h1>

<p align="center">
  <strong>Offline piano practice studio for Windows</strong><br />
  Falling notes, Bravura grand staff sheet music with 1 to 5 fingerings, built in piano sound, Wait mode, and more.
</p>

<p align="center">
  <a href="https://get.microsoft.com/installer/download/9n5lgzgv27b6?referrer=appbadge" target="_self">
    <img src="https://get.microsoft.com/images/en-us%20dark.svg" alt="Get it from Microsoft" width="200" />
  </a>
</p>

<p align="center">
  <a href="https://apps.microsoft.com/detail/9n5lgzgv27b6">Microsoft Store</a>
  &middot;
  <a href="https://github.com/dalaboompa/stavefall/releases/latest">Portable Releases</a>
  &middot;
  <a href="docs/USER_GUIDE.md">User Guide</a>
  &middot;
  <a href="https://github.com/dalaboompa/stavefall/issues/new?labels=bug">Report Bug</a>
  &middot;
  <a href="https://github.com/dalaboompa/stavefall/issues/new?labels=enhancement">Request Feature</a>
</p>

</div>

<br />

<p align="center">
  <img src="docs/images/practice-split-view.png" alt="Stavefall Split View with Bravura grand staff sheet music synced above Falling Notes and an 88 key piano keyboard" width="100%" />
</p>

## About Stavefall

Stavefall is a quiet, focused piano practice studio made natively for Windows with WinUI 3 and Fluent 2. Plug in a USB MIDI keyboard or connect a Bluetooth LE MIDI digital piano, pick a piece, and start playing. Even without a piano next to you, Stavefall turns your computer keyboard into a two octave **PC Piano** with a responsive built in piano sound engine so you can read through a new piece right away.

> [!NOTE]
> **100% Offline and Private Forever:** Stavefall needs no account, no subscription, and no internet connection. There are no ads and no telemetry. Every song, setting, and practice session lives locally on your PC, and you can export or restore everything in one click as a `.zip` backup.

## What You Can Do

* **Three synced ways to read music:** Switch live between **Falling Notes** (an interactive 88 key keyboard with optional 1 to 5 fingerings), **Bravura Grand Staff Sheet Music** (smooth continuous measure scrolling, flat and sharp note labels, staggered chord labels, and finger numbers), and **Split View** showing both together.
* **Offline Auto Fingering:** Generate comfortable 1 to 5 piano fingerings for any MIDI or MusicXML piece right on your PC, powered by `marcomusy/pianoplayer` v3.0.2 with an exact Viterbi dynamic programming solver. Pick from 7 pianist hand sizes (XXS to XXL), choose Auto or 5 to 9 notes of lookahead depth, keep existing MusicXML fingerings as anchors or replace them all, target the whole song or a specific bar range, toggle finger numbers anytime, undo in one click, and keep your fingerings saved per song.
* **Practice modes that match your pace:** **Wait** mode pauses at each note or chord until you play the right keys together. **Play Along** keeps steady time, waits for your first key by default (or gives you a 0 to 10 second countdown), and automatically rewinds to the last note or chord when you pause in the middle of a song. **Listen** lets you hear the piece at any speed before playing.
* **Focused drills for tricky bars:** Practice **Both**, **Right**, or **Left** hand on its own (with optional auto play for the other hand), slow down or speed up anywhere from 25% to 150%, hold `Shift` and drag across the top timeline to loop any section, ramp speed gradually with **Speed Trainer**, and jump straight to your toughest measure with **Loop this bar** right after a run finishes.
* **48 starter pieces plus your own scores:** Begin immediately with 48 graded public domain pieces (12 each across Beginner, Elementary, Intermediate, and Advanced), or bring in your own Standard MIDI (`.mid`, `.midi`) and MusicXML (`.musicxml`, `.mxl`, `.xml`) files via **Import Song**, drag and drop, or File Explorer. Search instantly across titles and filenames, and sort your library in 8 saved orders.
* **Plug and play audio and MIDI:** Stavefall automatically detects standard USB MIDI and Bluetooth LE MIDI pianos through WinRT MIDI 1.0 (`Windows.Devices.Midi`) and `WinMM`, reconnects cleanly if a cable is replugged, and handles sustain pedal (`CC64`) input. Out of the box, its built in SIMD piano synthesizer runs over WASAPI with standby auto recovery when speakers reconnect, independent piano and metronome volume controls, zero audio thread allocations, and **PC Piano** activating automatically whenever no hardware keyboard is connected.
* **Local progress tracking and portable backups:** Follow your accuracy trend, personal bests, completed runs, mode and section filters, and clickable mistake hotspots in **Progress**. Export your history to `.csv`, or back up and restore your entire library, history, and settings with a single `.zip` file.
* **Made for Windows and accessibility:** Styled with Fluent 2 Light, Dark, and Windows High Contrast themes, confirmation dialogs for destructive actions, color plus shape grading cues, full localized screen reader UI Automation (`AutomationPeer`) support across all four Skia canvases, and complete 8 language localization including Arabic right to left layout.

## Screenshots

### Auto Fingering on Sheet Music and Falling Notes

Generate ergonomic 1 to 5 fingerings offline for your hand size with one click from the practice toolbar, displayed across both Bravura sheet music and falling note blocks with instant Undo.

<p align="center">
  <img src="docs/images/practice-auto-fingering.png" alt="Stavefall Auto Fingering showing generated 1 to 5 finger numbers on both Bravura grand staff sheet music and Falling Notes blocks" width="100%" />
</p>

### Falling Notes Practice View

Practice with an interactive 88 key keyboard, measure lines, top overview timeline, and live combo and accuracy feedback.

<p align="center">
  <img src="docs/images/practice-falling-notes.png" alt="Stavefall Falling Notes view with an 88 key keyboard, bar lines, top timeline, and live combo and accuracy display" width="100%" />
</p>

### Progress Tracking and Settings (Light and Dark Themes)

Review accuracy trends and completed runs in Light theme, or tune MIDI, built in piano audio, latency calibration, appearance, and language in Dark theme.

<p align="center">
  <img src="docs/images/progress-and-settings.png" alt="Stavefall Practice Progress accuracy chart in Light theme beside the Settings page in Dark theme" width="100%" />
</p>

## Languages

Stavefall speaks **8 languages** natively. It follows your Windows display language automatically by default (matching regional variants like British English, Mexican Spanish, Canadian French, Austrian German, or Egyptian Arabic), and you can switch anytime in **Settings > Display Language**:

* **English**
* **简体中文** (Simplified Chinese)
* **日本語** (Japanese)
* **한국어** (Korean)
* **Español** (Spanish)
* **Français** (French)
* **Deutsch** (German)
* **العربية** (Arabic, full right to left layout)

## Getting Started

### What You Need

* **Windows:** Windows 10 version 1809 (build 17763) or later, or Windows 11 on 64 bit Intel/AMD (x64) or ARM64 PCs.
* **Piano hardware (optional):** Any standard USB MIDI keyboard or Bluetooth LE MIDI digital piano. If you do not have one handy, Stavefall's **PC Piano** lets you play right on your computer keyboard with built in piano audio.
* **Extra runtimes:** None needed for the Microsoft Store or portable zip downloads. Both bundle the `.NET 10` and Windows App SDK runtimes.
* **Building from source only:** [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (version pinned in [global.json](global.json)) and PowerShell (`pwsh` or Windows PowerShell 5.1). Packaging MSIX bundles also uses the Windows SDK (`makeappx.exe` and `makepri.exe`) or `Microsoft.Windows.SDK.BuildTools`.

### Option 1: Install from the Microsoft Store (Recommended)

Download Stavefall from the **[Microsoft Store](https://apps.microsoft.com/detail/9n5lgzgv27b6)** for automatic updates, clean MSIX packaging, native x64 and ARM64 support, and double click File Explorer associations for `.mid`, `.midi`, `.musicxml`, and `.mxl` files.

### Option 2: Download a Portable Zip

1. Grab the archive for your PC from **[GitHub Releases](https://github.com/dalaboompa/stavefall/releases/latest)**:
   * `Stavefall-win-x64.zip` for 64 bit Intel and AMD PCs
   * `Stavefall-win-arm64.zip` for Windows 11 ARM64 PCs
   * Optional: check file integrity with `SHA256SUMS.txt`
2. Extract the zip to any folder you like (for example, `C:\Apps\Stavefall`).
3. Double click `Stavefall.App.exe`.

### Option 3: Build from Source

```powershell
git clone https://github.com/dalaboompa/stavefall.git
cd stavefall
.\build.ps1
```

`build.ps1` finds your `.NET 10 SDK`, restores locked NuGet packages (`packages.lock.json`), checks native assets for both x64 and ARM64, verifies code formatting, builds with strict Roslyn analyzers (`TreatWarningsAsErrors=true`), runs the full automated test suite, and builds clean self contained release zips under `dist\`.

Handy commands for day to day development:

```powershell
# Fast local build and test without creating release zips
.\build.ps1 -SkipPublish

# Build x64 and arm64 MSIX packages plus the combined .msixbundle in dist\msix\
.\scripts\build-msix.ps1

# Regenerate app icons, MSIX tiles, and Store art from SVG masters
python branding/generate-assets.py
python scripts/verify-branding-assets.py
```

## Quick Start in Five Steps

1. **Connect your keyboard (or play right away on PC Piano):** Plug in a USB MIDI piano or pair a Bluetooth LE MIDI keyboard in Windows **Settings > Bluetooth & devices**. Stavefall connects automatically and shows your instrument in the top right title bar. Without a hardware keyboard attached, **PC Piano** turns on by itself with built in piano audio ready to go.
2. **Pick or import a piece:** Start with any of the **48 graded starter pieces**, search by title or filename, sort your library across 8 saved orders (Default, Title A to Z or Z to A, Recently practiced, Best score, Shortest or longest duration, and Recently added), or import `.mid`, `.midi`, `.musicxml`, `.mxl`, and `.xml` files via **Import Song**, drag and drop, or File Explorer.
3. **Choose your mode, hand, and view:** Click **Start Practice**. New players start in **Wait** mode, which patiently holds on each note or chord until you play the right keys. Switch to **Play Along** (which waits for your first key by default, or counts you in over 0 to 10 seconds, and rewinds to the last chord if you pause mid piece) or **Listen**. Pick **Both**, **Right**, or **Left** hand, toggle **Auto Fingering** for instant 1 to 5 finger suggestions, and switch live between **Falling Notes**, **Sheet Music**, and **Split View**.
4. **Calibrate audio timing only if needed:** Wired USB MIDI with wired speakers or headphones works cleanly at `0.0 ms`. If Bluetooth headphones add a noticeable delay, open **Settings > Calibrate**, tap along with the beat, and save your offset.
5. **Loop tough bars and track your progress:** Press `Space` to start, hold `Shift` and drag on the top timeline to loop a tricky passage, click **Loop this bar** on the **Run Complete** screen to drill the bar where you missed the most notes, check your trends in **Progress**, and use **Settings** anytime to change themes, switch languages, or export and restore `.zip` backups.

## Keyboard Shortcuts

Press **`F1`** or **`?`** anywhere inside Stavefall to open the shortcuts guide. The full shortcut list lives in the [User Guide](docs/USER_GUIDE.md).

* **`Space`**: Play or pause (also taps the beat with `Enter` during Latency Calibration)
* **`Ctrl+R`** (or **`R`**): Restart the current song or active loop (use `Ctrl+R` when PC Piano is active)
* **`[`** and **`]`**: Set the loop start or end bar at your current position
* **`Plus`**, **`Equals`**, and **`Minus`**: Nudge tempo up or down by 5% (between 25% and 150%)
* **`Ctrl+W`** (or **`W`**): Switch between **Wait** and **Play Along**
* **`Ctrl+H`** (or **`H`**): Cycle active hand (`Both`, `Right`, `Left`)
* **`Ctrl+Shift+F`**: Open the **Auto Fingering** dialog
* **`F1`** or **`?`**: Open or close the Shortcuts Help overlay
* **`Esc`**: Close an open dialog or overlay (or clear Library search)

## Built With

* [![.NET 10][dotnet_shield]](https://dotnet.microsoft.com/) Self contained `.NET 10` LTS runtime with ReadyToRun for x64 and ARM64
* [![WinUI 3][winui_shield]](https://learn.microsoft.com/windows/apps/winui/winui3/) Native Windows App SDK `2.7.2` and Fluent 2 (`MicaBackdrop`, Light, Dark, and High Contrast themes on Windows 10 1809+ and Windows 11)
* [![SkiaSharp][skiasharp_shield]](https://github.com/mono/SkiaSharp) Smooth VSync aligned 2D rendering for Falling Notes, Sheet Music, Timeline, and Accuracy Chart
* [![CommunityToolkit.Mvvm][mvvm_shield]](https://github.com/CommunityToolkit/dotnet) Source generated MVVM bindings
* **[Bravura (SMuFL)](https://www.smufl.org/fonts/)** Open source music engraving font (SIL Open Font License 1.1)
* **Zero external audio or MIDI libraries:** `Stavefall.Core` and `Stavefall.Midi` are 100% pure managed C#, including the SIMD built in piano synth over WASAPI, streaming MusicXML importer, span based MIDI parser, exact Viterbi DP `PianoPlayer` auto fingering solver, and WinRT plus WinMM MIDI backends

## Testing, Formal Verification, and Layout

Stavefall is backed by over **1,240 automated tests** across unit, ViewModel, DSP, localization, layout, packaging, and live WinUI 3 end to end suites. It also includes a zero dependency property testing engine with **55 historical bug property tests**, **19 machine checked formal invariant proofs** (covering contrast math, pitch to staff bijections, MIDI normalization, synth stability, and posture memory safety), and **26 resolved counterexamples** documented in [docs/INVARIANTS_AND_PROOFS.md](docs/INVARIANTS_AND_PROOFS.md).

```text
Stavefall/
├── src/
│   ├── Stavefall.Core/         # Pure managed engine: MIDI/MusicXML parsers, Auto Fingering, grading, storage
│   ├── Stavefall.Midi/         # Hardware MIDI abstraction and WinMM backend (zero external deps)
│   └── Stavefall.App/          # WinUI 3 shell, SkiaSharp canvases, BuiltInPianoSynth, WinRT BLE MIDI, 8 locales
├── tests/
│   ├── Stavefall.Core.Tests/   # Unit, property, formal proof, and counterexample tests
│   ├── Stavefall.App.Tests/    # ViewModel, DSP, localization/RTL, layout, backup, and invariant tests
│   └── Stavefall.E2E.Tests/    # Live WinUI 3 E2E, MSIX packaging, branding, and screenshot suites
├── branding/                   # Fluent 2 SVG icon masters, asset generator, and Store promotional art
├── packaging/msix/             # AppxManifest.xml template and 78 generated MSIX visual assets
├── scripts/                    # MSIX bundling (build-msix.ps1), Store import builder, asset verification
└── docs/                       # User Guide, Architecture, Developer Guide, Formal Proofs, Privacy & Support
```

## Documentation

* **[User Guide](docs/USER_GUIDE.md)**: Setting up USB and Bluetooth MIDI keyboards, built in piano audio, troubleshooting, logs, importing scores, practice modes, loops, sheet music, settings, languages, and keyboard shortcuts
* **[Architecture](docs/ARCHITECTURE.md)**: WinUI 3 and Fluent 2 design, 6 Mermaid UML diagrams, SIMD piano synth, streaming MusicXML importer, WinRT and WinMM MIDI backends, storage safety, and crash diagnostics
* **[Developer Guide](docs/DEVELOPER_GUIDE.md)**: Toolchain pinning, static quality gates, benchmark hooks, x64 and ARM64 packaging, branding pipeline, and adding new practice modes
* **[Formal Invariants and Proofs](docs/INVARIANTS_AND_PROOFS.md)**: Property testing engine, 55 historical bug properties, 19 formal invariant proofs, and 26 resolved counterexamples
* **[Release Checklist](docs/RELEASE_CHECKLIST.md)**: Partner Center, WACK certification, and GitHub Pages verification steps
* **[Changelog](CHANGELOG.md)**: Complete version history including v1.4.0
* **[Privacy Policy](https://dalaboompa.github.io/stavefall/privacy/)** and **[Help & Support](https://dalaboompa.github.io/stavefall/support/)**

## Contributing

Bug reports, ideas, and pull requests are always welcome. Take a quick look at the [Developer Guide](docs/DEVELOPER_GUIDE.md) before opening a pull request so your setup matches the project's quality gates.

1. Fork the repository and create a branch for your change.
2. Keep formatting and Roslyn analyzers clean (`TreatWarningsAsErrors=true`).
3. Verify your build and tests locally:
   ```powershell
   .\build.ps1 -SkipPublish
   ```
4. Commit your changes, push your branch, and open a pull request.

## License

Stavefall is open source under the **MIT License**. See [LICENSE](LICENSE) for full terms and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for runtime, font, and starter repertoire license attributions.

## Acknowledgments

* **[Steinberg Bravura](https://github.com/steinbergmedia/bravura)** (SIL Open Font License 1.1) for SMuFL music engraving glyphs
* **[marcomusy/pianoplayer](https://github.com/marcomusy/pianoplayer)** (v3.0.2, MIT) for the piano auto fingering algorithm ported to C# and accelerated with an exact Viterbi dynamic programming solver
* **[Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK)**, **[SkiaSharp](https://github.com/mono/SkiaSharp)**, and **[CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet)**
* The public domain classical composers and arrangers featured in the 48 piece starter library

[ci_shield]: https://img.shields.io/github/actions/workflow/status/dalaboompa/stavefall/ci.yml?branch=main&style=for-the-badge&logo=githubactions&logoColor=white&label=CI
[ci_url]: https://github.com/dalaboompa/stavefall/actions/workflows/ci.yml
[release_shield]: https://img.shields.io/github/v/release/dalaboompa/stavefall?sort=semver&display_name=tag&style=for-the-badge&logo=github&logoColor=white&color=2563EB&label=Release
[release_url]: https://github.com/dalaboompa/stavefall/releases/latest
[platform_shield]: https://img.shields.io/badge/Windows_10%2F11-x64_%7C_ARM64-0078D4?style=for-the-badge
[store_url]: https://apps.microsoft.com/detail/9n5lgzgv27b6
[languages_shield]: https://img.shields.io/badge/Languages-8_%2B_RTL-0284C7?style=for-the-badge
[license_shield]: https://img.shields.io/github/license/dalaboompa/stavefall?style=for-the-badge&color=16A34A
[license_url]: LICENSE
[dotnet_shield]: https://img.shields.io/badge/.NET_10-512BD4?style=flat-square&logo=dotnet&logoColor=white
[winui_shield]: https://img.shields.io/badge/WinUI_3-0078D4?style=flat-square
[skiasharp_shield]: https://img.shields.io/badge/SkiaSharp-2563EB?style=flat-square
[mvvm_shield]: https://img.shields.io/badge/CommunityToolkit.Mvvm-16A34A?style=flat-square
