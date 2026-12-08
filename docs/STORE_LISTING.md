# Microsoft Store listing: Stavefall 1.1

Text to paste into Partner Center (**Store listings > English (United States)**) and **Submission > Properties / Restricted capabilities**. Character limits are Partner Center's. Everything here matches what the app does today; update this file with the app, not after it.

## Product name

Stavefall

## Short description (up to 1,000 characters)

Learn piano with your USB or Bluetooth MIDI keyboard—or start right away with your computer keyboard and built-in piano audio. Notes fall onto an 88-key keyboard while grand-staff sheet music with fingerings scrolls beside you. Wait mode pauses until you play the right keys, so you learn at your own pace. Includes 48 graded starter pieces, MIDI and MusicXML import, and works 100% offline.

## Description (up to 10,000 characters)

Stavefall is a native Windows 11 / Windows 10 (WinUI 3 & Fluent 2) piano practice studio. Plug in a USB MIDI keyboard, pair a Bluetooth LE (BLE) MIDI piano, or turn on PC Piano and play out of the box with Stavefall's built-in low-latency piano sound engine.

**Play out of the box with Built-in Piano Audio**
- **Built-in Piano** (`BuiltInPiano`) is enabled by default using a low-latency WASAPI audio engine with realistic velocity dynamics and sustain pedal (`CC64`) playback.
- Play immediately with **PC Piano**, on-screen touch/mouse keys, **Listen** mode, or a silent USB MIDI controller via **MIDI-thru**—no external synth or soundfont setup needed.
- Prefer your digital piano's own speakers? Switch playback output to **Piano speakers (MIDI Out)** anytime; if no physical output port is connected, Stavefall automatically falls back to Built-in Piano instead of playing silently.

**Learn at your own pace**
- **Wait mode** pauses at each upcoming note or chord until you play the right keys simultaneously, accepting slightly early anticipated notes and ignoring accidental re-strikes on already-held chord keys. New users start here.
- Practise **Right**, **Left**, or **Both** hands, with optional **Auto-Play Other Hand**.
- Slow down or speed up tempo (`25%`–`150%`), loop any bar range on the overview timeline, jump straight to your hardest measure with **Loop this bar** in the post-run summary, and let **Speed Trainer** step up the tempo after clean passes.

**See what you play**
- Switch live between **Falling Notes**, **Sheet Music** (grand staff rendered with the Bravura SMuFL font), or **Split View**.
- Sheet music displays **fingerings (`1–5`)** imported from MusicXML, minor-key enharmonic spelling, and key-signature cancellation naturals.
- Every note is graded **Perfect**, **Good**, **OK**, or **Miss**, with live combo and accuracy. Hits, misses, wrong notes, and next keys use distinct shapes as well as colour (WCAG 1.4.1).

**48 graded pieces + MIDI & MusicXML import**
- Start immediately with **48 graded public-domain starter pieces** across **Beginner**, **Elementary**, **Intermediate**, and **Advanced** levels—from *Mary Had a Little Lamb* and *Ode to Joy* to *Für Elise*, Bach's *Invention No. 1*, and Chopin's *Waltz Op. 64 No. 2*.
- Import **Standard MIDI Files** (`.mid`, `.midi`, Type 0 or Type 1) and **MusicXML** scores (`.musicxml`, compressed `.mxl`, and MusicXML `.xml`) via the **Import Song** button, by **dragging and dropping files anywhere onto the Stavefall window**, or by **opening `.mid`, `.midi`, `.musicxml`, or `.mxl` files directly from Windows File Explorer**.

**USB, Bluetooth LE & multi-client MIDI**
- Connects automatically to class-compliant USB MIDI keyboards and **Bluetooth LE (BLE) MIDI** devices via Windows MIDI Services (`WinRT`) and WinMM, with multi-client port sharing on supported Windows 11 systems and staged automatic USB hotplug reconnection.

**Track your progress & back up locally**
- Every graded run is saved locally with accuracy over time, personal bests, and top mistake bars.
- Export run history to **CSV**, or create and restore complete `.zip` backups (**Export Backup** / **Restore Backup**) directly inside **Settings**.

**Private, accessible, and global-ready**
- **100% offline:** no account, no subscription, no ads, no analytics, and no internet connections.
- Built with **Fluent 2** and **Mica**, supporting Windows Light, Dark, and **Contrast themes**, Windows **Text size** scaling, **UI Automation (UIA)** screen-reader support across every canvas and control, WCAG AA contrast, multi-language localization, and **Right-to-Left (RTL)** layout support.

## What's new in this version (up to 1,500 characters)

Stavefall 1.1 adds smarter practice flow, fast library search & sorting, and smoother sheet music:
- Play-mode start readiness: choose "Wait for first key" (new default) or a configurable Ready Countdown (default 3 seconds, adjustable 0–10 s in Settings) whenever starting or resuming in Play Along mode.
- Mid-song pause rewind: pausing mid-song in Play Along automatically rewinds to the last note or chord position at or just before the pause point so you can replay missed notes cleanly on resume.
- Song Library search & sort: filter songs instantaneously by title or filename, sort across 8 persisted orders (Default, Title A–Z/Z–A, Recently practiced, Best score, Duration, Recently added), and enjoy cleaner header/card alignment.
- Smoother Sheet Music: eliminated playhead/scroll jumps across measure boundaries, centered the playhead on note onsets, improved dense measure/chord label spacing, and snapped barlines cleanly across every section.

## Product features (up to 20, each up to 200 characters)

1. Built-in low-latency piano sound engine with sustain pedal (CC64) and MIDI-thru out of the box
2. Falling notes onto an 88-key keyboard, Bravura grand-staff sheet music, or Split View
3. Wait mode pauses until you play the right keys; Play Along and Listen modes included
4. 48 graded public-domain starter pieces from Beginner to Advanced
5. Imports Standard MIDI (.mid, .midi) and MusicXML (.musicxml, .mxl, .xml) with 1–5 fingerings
6. Open .mid, .midi, .musicxml, and .mxl files from File Explorer or drag and drop onto the window
7. Practise Right, Left, or Both hands with optional Auto-Play Other Hand
8. Tempo from 25% to 150%, timeline bar loops, "Loop this bar", and Speed Trainer
9. Perfect / Good / OK / Miss grading with combo, accuracy, and color + shape cues
10. Works with USB MIDI and Bluetooth LE (BLE) MIDI keyboards via WinRT and WinMM
11. PC Piano: play two octaves on your computer keyboard when no piano is connected
12. Practice history, personal bests, accuracy chart, CSV export, and in-app .zip Backup & Restore
13. Native WinUI 3 & Fluent 2 UI with Light, Dark, and Windows Contrast themes + text size scaling
14. UI localization and Right-to-Left (RTL) layout support, plus screen-reader UIA on all canvases
15. 100% offline: no account, no ads, no telemetry, and no network access

## Screenshots (1920 x 1080)

Generate them on Windows from the WinUI 3 build (`tests\Stavefall.E2E.Tests\Tools\StoreScreenshots.cs`) so they use native Fluent 2 and Windows fonts:

```powershell
$env:STAVEFALL_STORE_SCREENSHOTS_DIR = "$PWD\artifacts\store-screenshots"
dotnet test tests\Stavefall.E2E.Tests -c Release -p:Platform=x64 --filter Category=StoreScreenshots
```

| File | Caption (up to 200 characters) |
|---|---|
| `01-library.png` | Start with 48 graded starter pieces, or import MIDI and MusicXML files by drag-and-drop. |
| `02-falling-notes.png` | Notes fall onto an 88-key keyboard with Built-in Piano audio and real-time grading. |
| `03-wait-mode.png` | Wait mode pauses until you play the right keys; color and shape cues keep feedback clear. |
| `04-sheet-music.png` | Grand-staff sheet music with Bravura engraving, 1–5 fingerings, and hit/miss highlights. |
| `05-progress.png` | Track accuracy over time, inspect mistake bars, and back up or restore your library. |

## Search terms (up to 7)

piano, learn piano, piano practice, MIDI keyboard, sheet music, MusicXML, falling notes

## Additional system requirements

- **Recommended:** a class-compliant USB MIDI keyboard or Bluetooth LE (BLE) MIDI digital piano (no extra driver required on Windows 10/11).
- **Minimum:** Windows 10 version 1809 (build 17763) or later, `x64` or `ARM64`. Input: keyboard and mouse, or touch.

## Category

Music (Education also fits; Partner Center takes one primary category).

## Restricted Capability Justification (`runFullTrust`)

Paste the text below into Partner Center's **Restricted capabilities (`runFullTrust`) justification** field during Store submission:

> Stavefall is a packaged WinUI 3 desktop application (`EntryPoint="Windows.FullTrustApplication"`) for practicing piano offline with physical MIDI hardware and low-latency audio. It declares `runFullTrust` solely for standard Win32 desktop interoperability required by its core functionality:
>
> 1. **Low-latency audio and MIDI hardware access:** Stavefall uses Windows WASAPI COM interop (`IAudioClient` / `IAudioRenderClient`) and `winmm.dll` (`waveOut` / WinMM MIDI) alongside WinRT `Windows.Devices.Midi` to render real-time synthesized piano audio and communicate with class-compliant USB MIDI keyboards with minimal latency.
> 2. **User-initiated file access and Explorer diagnostics:** Stavefall registers file type associations for `.mid`, `.midi`, `.musicxml`, and `.mxl` files so users can open scores from File Explorer, supports drag-and-drop score import, exports/restores user-selected `.zip` backups and `.csv` practice logs, and launches File Explorer to the physical `LocalCache\Local\Stavefall\logs` directory when users select **Open Logs** for support.
>
> Stavefall declares **no other capabilities** (no `internetClient`, no `microphone`, no `webcam`, no `location`) and operates 100% offline without network communication or telemetry.

## Age rating (IARC questionnaire)

The answers that apply to Stavefall: no violence, fear, sexual content, language, controlled substances or gambling; no user-to-user communication or user-generated content shared with others; no location sharing; no in-app purchases; no unrestricted internet access. This should give the lowest rating (for example, PEGI 3 / ESRB Everyone).

## URLs

- Privacy policy: https://dalaboompa.github.io/stavefall/privacy/ (from `docs/privacy.md`, after GitHub Pages is on)
- Website: https://github.com/dalaboompa/stavefall
- Support: https://dalaboompa.github.io/stavefall/support/

## Copyright

© 2026 Stavefall Contributors. Starter song melodies are in the public domain; their arrangements are part of Stavefall.

## Decided by you in Partner Center

- Price and free trial
- Markets
- Publisher display name (also in `packaging/msix/identity.json`)
