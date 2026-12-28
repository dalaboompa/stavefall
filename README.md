<a id="readme-top"></a>

<div align="center">

[![CI][ci-shield]][ci-url]
[![GitHub Release][release-shield]][release-url]
[![Platform][platform-shield]][store-url]
[![Languages][languages-shield]](#supported-languages)
[![License][license-shield]][license-url]

<br />

<a href="https://apps.microsoft.com/detail/9n5lgzgv27b6">
  <img src="src/Stavefall.App/Assets/stavefall-256.png" alt="Stavefall App Icon" width="120" height="120" />
</a>

<h1 align="center">Stavefall</h1>

<p align="center">
  <strong>Offline piano practice studio for Windows</strong><br />
  Falling notes, Bravura grand-staff sheet music with 1–5 fingerings, Built-in Piano audio, Wait mode, and 8 native languages — 100% offline with no account or subscription.
</p>

<p align="center">
  <a href="https://get.microsoft.com/installer/download/9n5lgzgv27b6?referrer=appbadge" target="_self" >
      <img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200"/>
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
  <img src="docs/images/practice-split-view.png" alt="Stavefall Split View showing Bravura grand-staff sheet music synced above Falling Notes and an 88-key keyboard" width="100%" />
</p>

---

<details>
  <summary><strong>Table of Contents</strong></summary>
  <ol>
    <li><a href="#about-stavefall">About Stavefall</a></li>
    <li><a href="#key-features">Key Features</a></li>
    <li><a href="#screenshots">Screenshots</a></li>
    <li><a href="#supported-languages">Supported Languages</a></li>
    <li>
      <a href="#getting-started">Getting Started</a>
      <ul>
        <li><a href="#system-requirements">System Requirements</a></li>
        <li><a href="#installation">Installation</a></li>
      </ul>
    </li>
    <li><a href="#5-step-quick-start">5-Step Quick Start</a></li>
    <li><a href="#keyboard-shortcuts">Keyboard Shortcuts</a></li>
    <li><a href="#built-with">Built With</a></li>
    <li><a href="#project-structure-and-documentation">Project Structure and Documentation</a></li>
    <li><a href="#contributing">Contributing</a></li>
    <li><a href="#license">License</a></li>
    <li><a href="#acknowledgments">Acknowledgments</a></li>
  </ol>
</details>

---

## About Stavefall

**Stavefall** is a native Windows desktop piano practice studio built with **WinUI 3 & Fluent 2**. Plug in any class-compliant **USB MIDI** keyboard or **Bluetooth LE (BLE) MIDI** digital piano—or start immediately on your computer keyboard (**PC Piano**) and touchscreen with Stavefall's low-latency **Built-in Piano** audio engine.

> [!NOTE]
> **100% Offline & Private Forever:** No account, no subscription, no ads, no telemetry, and no network access. Your entire song library, settings, and practice history stay locally on your PC and can be backed up or restored in one click as a `.zip` archive.

<p align="right">(<a href="#readme-top">back to top</a>)</p>

---

## Key Features

| Area | Highlights |
|---|---|
| **Three Synchronized Views** | Switch live between **Falling Notes** (88-key interactive keyboard with optional `1–5` fingerings), **Bravura Grand-Staff Sheet Music** (continuous smooth scrolling across measures, `1–5` fingerings, flat/sharp pitch labels, staggered chord labels), and **Split View** combining both. |
| **Offline Auto Fingering** | Near-instantly generate ergonomic `1–5` piano fingerings for any MIDI or MusicXML piece powered by **`marcomusy/pianoplayer` v3.0.2** using an exact Viterbi dynamic programming solver (up to **3,600x faster** on complex scores, `7` hand sizes `XXS–XXL`, `Auto` or `5–9` lookahead depth, keep-anchors or replace-all, whole song or bar range, `Show Fingerings` toggle, one-click Undo, and per-song persistence). |
| **Smart Practice Modes** | **Wait** mode pauses at each note or chord until you play the right keys simultaneously; **Play Along** supports configurable start readiness (**Wait for first key** by default, or an adjustable `0–10 s` **Ready countdown**) plus automatic **mid-song pause rewind** to the last note or chord onset; **Listen** mode auditions pieces at any tempo. |
| **Targeted Practice Drills** | Practice **Both**, **Right**, or **Left** hand independently (with optional **Auto-Play Other Hand**), adjust tempo from `25%` to `150%`, `Shift+Drag` on the top timeline to loop any section, ramp speed gradually with **Speed Trainer**, and jump straight to your highest-mistake measure via **Loop this bar** after each run. |
| **Searchable Song Library** | Ships with **48 graded starter pieces** (12 each across Beginner, Elementary, Intermediate, and Advanced), imports Standard MIDI (`.mid`, `.midi`) and streaming MusicXML (`.musicxml`, `.mxl`, `.xml` — **14x–17x faster** with **95% less memory**) via dialog, drag-and-drop, or File Explorer, and supports instant multi-term search plus **8 persisted sort orders**. |
| **Zero-Setup Audio & MIDI** | Auto-detects class-compliant **USB MIDI** and **Bluetooth LE (BLE) MIDI** keyboards (`WinRT` + `WinMM`) with staged hotplug reconnection and `CC64` sustain pedal support; plays responsive **SIMD Built-in Piano** audio (`WASAPI`, up to **34x faster**, 0 audio-thread allocations) out of the box and falls back automatically to **PC Piano** when no hardware keyboard is attached. |
| **Progress & Portable Data** | Track accuracy trends, personal bests, completed run history, and mistake hotspots; export history to `.csv` or back up and restore your complete library, history, and settings as a single `.zip` file. |
| **Fluent 2 & Accessibility** | Native Windows 11/10 design with Light, Dark, and Windows Contrast themes, adjustable text scaling, color + shape grading cues, full **UI Automation (`AutomationPeer`)** support across all four Skia canvases, and **8 native languages** including Right-to-Left (RTL) Arabic. |

<p align="right">(<a href="#readme-top">back to top</a>)</p>

---

## Screenshots

### Falling Notes Practice View
![Stavefall Falling Notes view with 88-key keyboard, bar lines, top timeline, and live combo/accuracy HUD](docs/images/practice-falling-notes.png)

### Progress & Settings (Light and Dark Themes)
![Stavefall Progress accuracy chart in Light theme and Settings page in Dark theme](docs/images/progress-and-settings.png)

<p align="right">(<a href="#readme-top">back to top</a>)</p>

---

## Supported Languages

Stavefall includes complete native UI localization across **8 languages** (selectable anytime in **Settings → Display Language**, or automatically matched from Windows via **System Default**):

| Language | Tag | Layout | Automatic Regional Fallback Examples |
|---|---|---|---|
| **English** | `en-US` | LTR | `en-GB`, `en-CA`, `en-AU` |
| **简体中文** | `zh-CN` | LTR | `zh-SG`, `zh-Hans` |
| **日本語** | `ja-JP` | LTR | `ja` |
| **한국어** | `ko-KR` | LTR | `ko` |
| **Español** | `es-ES` | LTR | `es-MX`, `es-AR`, `es-419` |
| **Français** | `fr-FR` | LTR | `fr-CA`, `fr-BE`, `fr-CH` |
| **Deutsch** | `de-DE` | LTR | `de-AT`, `de-CH` |
| **العربية** | `ar-SA` | **RTL** | `ar-EG`, `ar-AE`, `ar-MA` |

<p align="right">(<a href="#readme-top">back to top</a>)</p>

---

## Getting Started

### System Requirements

| Requirement | Details |
|---|---|
| **Operating System** | Windows 10 version 1809 (build 17763) or later / Windows 11 (`win-x64` or `win-arm64`) |
| **Piano Hardware** *(Optional)* | Any class-compliant USB MIDI keyboard or Bluetooth LE (BLE) MIDI digital piano (`WinRT` & `WinMM`), or use the built-in **PC Piano** computer-keyboard fallback with **Built-in Piano** audio |
| **Runtime (Store / Portable)** | None required — both the Microsoft Store MSIX package and self-contained release zips bundle the `.NET 10` and Windows App SDK runtimes |
| **Build Tools (Source Only)** | [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (pinned via [global.json](global.json)) and PowerShell (`pwsh` or Windows PowerShell 5.1); Windows SDK (`makeappx.exe`, `makepri.exe`) or `Microsoft.Windows.SDK.BuildTools` for MSIX packaging |

### Installation

#### Option A: Microsoft Store (Recommended)

Install directly from the **[Microsoft Store](https://apps.microsoft.com/detail/9n5lgzgv27b6)** for automatic updates, clean MSIX sandboxing, native `x64` and `arm64` support, and File Explorer associations for `.mid`, `.midi`, `.musicxml`, and `.mxl` files.

#### Option B: Portable Self-Contained Release

1. Download the archive matching your PC architecture from **[GitHub Releases](https://github.com/dalaboompa/stavefall/releases/latest)**:
   - `Stavefall-win-x64.zip` — 64-bit Intel / AMD PCs
   - `Stavefall-win-arm64.zip` — Windows 11 ARM64 PCs
   - *(Optional)* Verify checksums against `SHA256SUMS.txt`
2. Extract the archive to any folder (for example, `C:\Apps\Stavefall`).
3. Run `Stavefall.App.exe`.

#### Option C: Build from Source

```powershell
git clone https://github.com/dalaboompa/stavefall.git
cd stavefall
.\build.ps1
```

`build.ps1` automatically locates a compatible `.NET 10 SDK`, restores packages in locked mode (`packages.lock.json`), verifies `win-x64` and `win-arm64` native assets, enforces formatting (`dotnet format --verify-no-changes`), builds with Roslyn analyzers (`AnalysisMode=Recommended`, `TreatWarningsAsErrors=true`), runs all **1,236 tests** across `Stavefall.Core.Tests`, `Stavefall.App.Tests`, and `Stavefall.E2E.Tests` (including **55** historical-bug property tests, **19** machine-checked formal invariant proofs, and **26** resolved counterexamples documented in [docs/INVARIANTS_AND_PROOFS.md](docs/INVARIANTS_AND_PROOFS.md)), and packages hook-free self-contained archives into `dist\Stavefall-win-x64.zip` and `dist\Stavefall-win-arm64.zip`.

Useful development commands:

```powershell
# Fast build & test without packaging release zips
.\build.ps1 -SkipPublish

# Build x64 + arm64 MSIX packages and combined .msixbundle under dist\msix\
.\scripts\build-msix.ps1

# Regenerate app icons, MSIX tiles, and Store promotional artwork from SVG sources
python branding/generate-assets.py
python scripts/verify-branding-assets.py
```

<p align="right">(<a href="#readme-top">back to top</a>)</p>

---

## 5-Step Quick Start

1. **Connect your piano (or play with PC Piano):**<br />
   Plug in a USB MIDI keyboard or pair a Bluetooth LE (BLE) MIDI piano in Windows **Settings → Bluetooth & devices**. Stavefall connects automatically and shows `Connected: <device>` in the top-right title bar. Without hardware attached, **PC Piano: ON** activates automatically with **Built-in Piano** audio enabled out of the box.
2. **Browse, search, sort, or import songs:**<br />
   Your library starts with **48 graded starter pieces**. Filter instantly by title or filename, sort across **8 persisted orders** (Default, Title A–Z/Z–A, Recently practiced, Best score, Duration shortest/longest, Recently added), or import `.mid`, `.midi`, `.musicxml`, `.mxl`, and `.xml` files via **Import Song**, drag-and-drop, or double-clicking in File Explorer.
3. **Choose your hand, mode, and view:**<br />
   Click **Start Practice**. New users begin in **Wait** mode (pauses until you press the right keys); switch to **Play Along** (waits for your first key by default, or uses an adjustable `0–10 s` countdown, and rewinds to the last note/chord on mid-song pause) or **Listen**. Pick **Both**, **Right**, or **Left** hand and switch live between **Falling Notes**, **Sheet Music**, and **Split View**.
4. **Calibrate timing only if needed (optional):**<br />
   Wired USB MIDI + wired audio works cleanly at `0.0 ms`. If Bluetooth headphones introduce lag, open **Settings → Calibrate**, tap along with the beat, and click **Save & Apply**.
5. **Loop, review, and back up:**<br />
   Press `Space` to start, `Shift+Drag` on the top timeline to loop tricky bars, click **Loop this bar** on the **Run Complete** summary to drill your highest-mistake measure, review trends in **Progress**, and use **Settings** anytime to switch themes, change **Display Language**, or **Export / Restore Backup** `.zip` archives.

<p align="right">(<a href="#readme-top">back to top</a>)</p>

---

## Keyboard Shortcuts

Press **`F1`** or **`?`** anywhere in Stavefall to open the in-app Shortcuts Help overlay. See the [User Guide](docs/USER_GUIDE.md#9-keyboard-shortcuts--accessibility) for the full list.

| Shortcut | Action |
|---|---|
| `Space` | Play / Pause *(or tap beat during active Latency Calibration)* |
| `Ctrl+R` *(or `R`)* | Restart song or active loop *(use `Ctrl+R` when PC Piano is on)* |
| `[` / `]` | Set loop start / end bar at current position |
| `+` / `-` | Adjust tempo `+5%` / `-5%` (`25%`–`150%`) |
| `Ctrl+W` *(or `W`)* | Toggle **Wait** vs. **Play Along** mode |
| `Ctrl+H` *(or `H`)* | Cycle active hand (`Both` → `Right` → `Left`) |
| `Ctrl+Shift+F` | Open **Auto Fingering** configuration dialog |
| `F1` or `?` | Open / close Shortcuts Help overlay |
| `Esc` | Close active overlay / dialog *(or clear Library search)* |

<p align="right">(<a href="#readme-top">back to top</a>)</p>

---

## Built With

- [![.NET 10][dotnet-shield]](https://dotnet.microsoft.com/) — Self-contained `.NET 10` LTS runtime with ReadyToRun (`win-x64` & `win-arm64`)
- [![WinUI 3][winui-shield]](https://learn.microsoft.com/windows/apps/winui/winui3/) — Native Windows App SDK `2.7.2` & Fluent 2 (`MicaBackdrop`, Light/Dark/Contrast themes, Windows 10 1809+ & Windows 11)
- [![SkiaSharp][skiasharp-shield]](https://github.com/mono/SkiaSharp) — VSync-synchronized 2D rendering for Falling Notes, Sheet Music, Timeline, and Accuracy Chart
- [![CommunityToolkit.Mvvm][mvvm-shield]](https://github.com/CommunityToolkit/dotnet) — Source-generated MVVM bindings
- **[Bravura (SMuFL)](https://www.smufl.org/fonts/)** — Standard Music Font Layout engraving font (`OFL-1.1`)
- **Zero third-party audio or MIDI runtime dependencies** — `Stavefall.Core` and `Stavefall.Midi` are 100% pure managed C# (SIMD `BuiltInPianoSynth` over WASAPI, streaming `MusicXmlImporter` & span-based SMF parser, exact Viterbi DP `PianoPlayer` auto-fingering, `WinRtMidiBackend` + `WinMmMidiBackend`)

<p align="right">(<a href="#readme-top">back to top</a>)</p>

---

## Project Structure and Documentation

```text
Stavefall/
├── src/
│   ├── Stavefall.Core/         # Pure managed engine: SMF/MusicXML parsers, NoteGrader, PracticeEngine, storage
│   ├── Stavefall.Midi/         # Hardware MIDI abstraction & WinMM backend (zero third-party deps)
│   └── Stavefall.App/          # WinUI 3 shell, SkiaSharp canvases, BuiltInPianoSynth, WinRT BLE MIDI, 8 .resx locales
├── tests/
│   ├── Stavefall.Core.Tests/   # Unit, property (B-01..B-55), formal-proof & counterexample tests
│   ├── Stavefall.App.Tests/    # ViewModel, DSP, localization/RTL, layout, backup & invariant tests
│   └── Stavefall.E2E.Tests/    # Live WinUI 3 E2E, MSIX packaging, branding, and screenshot suites
├── branding/                   # Fluent 2 SVG icon masters, asset generator, and Store promotional art
├── packaging/msix/             # AppxManifest.xml template & 78 generated MSIX visual assets
├── scripts/                    # MSIX bundling (build-msix.ps1), Store import builder, asset verification
└── docs/                       # User Guide, Architecture, Developer Guide, Formal Proofs, Privacy & Support
```

### Documentation Index

- **[User Guide](docs/USER_GUIDE.md)** — USB/BLE MIDI setup, Built-in Piano audio, troubleshooting, diagnostic logs, MIDI/MusicXML import, practice modes, loops, sheet music, settings, localization/RTL, and shortcuts
- **[Architecture](docs/ARCHITECTURE.md)** — WinUI 3 / Fluent 2 design, 6 Mermaid UML diagrams, SIMD `BuiltInPianoSynth`, streaming `MusicXmlImporter`, `WinRtMidiBackend` + `WinMmMidiBackend`, storage durability, and crash diagnostics
- **[Developer Guide](docs/DEVELOPER_GUIDE.md)** — Toolchain pinning (`global.json`, `packages.lock.json`), static quality gates, `EnableBenchmarkHook`, `win-x64`/`win-arm64` packaging, branding asset pipeline, and extending practice modes
- **[Formal Invariants & Proofs](docs/INVARIANTS_AND_PROOFS.md)** — Zero-dependency property-testing engine, 55 historical-bug property tests (`B-01..B-55`), 19 machine-checked formal invariant proofs (`PROOF-01..19`), and 26 resolved counterexamples (`CE-01..CE-26`)
- **[Release Checklist](docs/RELEASE_CHECKLIST.md)** — Partner Center, WACK, and GitHub Pages release verification steps
- **[Changelog](CHANGELOG.md)** — Full version history and notable changes (including v1.3.0)
- **[Privacy Policy](https://dalaboompa.github.io/stavefall/privacy/)** & **[Help & Support](https://dalaboompa.github.io/stavefall/support/)**

<p align="right">(<a href="#readme-top">back to top</a>)</p>

---

## Contributing

Contributions, bug reports, and feature ideas are welcome! Before opening a pull request, please review the [Developer Guide](docs/DEVELOPER_GUIDE.md) for toolchain and quality-gate details.

1. **Fork** the repository and create your feature branch (`git checkout -b feat/your-feature`).
2. Make your changes while keeping formatting and Roslyn analyzers clean (`TreatWarningsAsErrors=true`, `AnalysisMode=Recommended`, `--locked-mode`).
3. Verify locally with:
   ```powershell
   .\build.ps1 -SkipPublish
   ```
4. **Commit** your changes (`git commit -m "Add your feature"`), **push** to your branch, and open a **Pull Request**.

<p align="right">(<a href="#readme-top">back to top</a>)</p>

---

## License

Distributed under the **MIT License**. See [LICENSE](LICENSE) for full terms and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for complete runtime, font, and starter-repertoire license attributions.

<p align="right">(<a href="#readme-top">back to top</a>)</p>

---

## Acknowledgments

- **[Steinberg Bravura](https://github.com/steinbergmedia/bravura)** (`SIL OFL-1.1`) for SMuFL music engraving glyphs
- **[marcomusy/pianoplayer](https://github.com/marcomusy/pianoplayer)** (`v3.0.2`, `MIT`) for the piano auto-fingering optimization algorithm ported to C# (accelerated with an exact Viterbi DP solver, up to 3,600x faster)
- **[Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK)**, **[SkiaSharp](https://github.com/mono/SkiaSharp)**, and **[CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet)**
- Public-domain classical composers and arrangers represented in the 48-piece starter repertoire

<p align="right">(<a href="#readme-top">back to top</a>)</p>

<!-- Markdown link & badge reference definitions -->
[ci-shield]: https://img.shields.io/github/actions/workflow/status/dalaboompa/stavefall/ci.yml?branch=main&style=for-the-badge&logo=githubactions&logoColor=white&label=CI
[ci-url]: https://github.com/dalaboompa/stavefall/actions/workflows/ci.yml
[release-shield]: https://img.shields.io/github/v/release/dalaboompa/stavefall?style=for-the-badge&logo=github&color=2563EB
[release-url]: https://github.com/dalaboompa/stavefall/releases/latest
[platform-shield]: https://img.shields.io/badge/Windows_10%2F11-x64_%7C_ARM64-0078D4?style=for-the-badge&logo=windows11&logoColor=white
[store-url]: https://apps.microsoft.com/detail/9n5lgzgv27b6
[languages-shield]: https://img.shields.io/badge/Languages-8_%2B_RTL-0284C7?style=for-the-badge
[license-shield]: https://img.shields.io/github/license/dalaboompa/stavefall?style=for-the-badge&color=16A34A
[license-url]: LICENSE
[dotnet-shield]: https://img.shields.io/badge/.NET_10-512BD4?style=flat-square&logo=dotnet&logoColor=white
[winui-shield]: https://img.shields.io/badge/WinUI_3-0078D4?style=flat-square&logo=windows11&logoColor=white
[skiasharp-shield]: https://img.shields.io/badge/SkiaSharp-2563EB?style=flat-square
[mvvm-shield]: https://img.shields.io/badge/CommunityToolkit.Mvvm-16A34A?style=flat-square
