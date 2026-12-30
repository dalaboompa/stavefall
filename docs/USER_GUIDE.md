# Stavefall User Guide

Stavefall is a native Windows (WinUI 3 & Fluent 2) piano practice app. Play with a USB MIDI keyboard, a Bluetooth LE (BLE) MIDI piano, or your computer keyboard (**PC Piano**)—with built-in piano sound out of the box. All song files, settings, and practice history stay locally on your Windows PC.

---

## 1. Connecting Your Piano & Audio Output

### Automatic Connection & Device Selection (USB & BLE MIDI)
Stavefall uses **WinRT MIDI 1.0 (`Windows.Devices.Midi`)** alongside **WinMM (`winmm.dll`)** to detect class-compliant USB MIDI keyboards and **Bluetooth Low Energy (BLE) MIDI** pianos with no extra drivers required:

1. **USB MIDI:** Connect your keyboard to your PC with a data-capable USB cable and turn it on.
   **Bluetooth MIDI:** Pair your BLE MIDI keyboard in Windows **Settings → Bluetooth & devices**, then launch Stavefall or click **Refresh Devices**.
2. Stavefall automatically chooses a physical MIDI input device in this order:
   1. The device you chose last time (saved in settings).
   2. On first launch (or when only one physical keyboard is connected), the connected physical keyboard. Virtual loopback/soft-synth ports (such as `loopMIDI`, `LoopBe`, `MIDI Yoke`, `Maple`, `Microsoft GS Wavetable`, or `VirtualMIDISynth`) are filtered out of automatic selection.
   3. If multiple physical MIDI devices are present and your saved device is absent, Stavefall prompts you to pick one.
3. Check the **MIDI & Audio Input** badge in the top-right title bar (click it to open the quick flyout):
   - **`Connected: <name>`** — Ready to play.
   - **`Choose Your Piano`** — Multiple keyboards are connected; choose yours in **MIDI Input Keyboard**.
   - **`No Piano Connected`** — No physical MIDI input is available (**PC Piano** activates automatically).
   - **`Port Busy (Retry)`** — Another program holds the MIDI port exclusively (click **Retry MIDI Connection** after closing it). On Windows 11 with WinRT multi-client MIDI, multiple apps can share supported ports automatically.

You can also configure MIDI devices anytime in **Settings → MIDI & Audio**.

### Live Keyboard & Sustain Pedal Feedback
- Pressing keys on your piano lights up the matching keys on the on-screen 88-key keyboard (A0–C8).
- Pressing your sustain pedal (MIDI `CC64`) displays the **`Sustain`** badge in the Practice header and sustains notes smoothly in **Built-in Piano** audio.

### Hotplug Support
If you plug in or unplug a USB MIDI cable while Stavefall is open, Windows notifies the app (`WM_DEVICECHANGE`) and Stavefall runs staged reconnection retries (**`250 ms` → `1000 ms` → `2500 ms`**) to reconnect your keyboard automatically once its driver finishes enumerating.

### Playback Audio Output Modes
Use **Playback Audio Output** in the top-right title-bar flyout (or in **Settings → MIDI & Audio**) to choose where Stavefall plays accompaniment, demonstration (`Listen`), count-in, and MIDI-thru audio:

| Output Mode | What It Does |
|---|---|
| **`Built-in Piano` (`BuiltInPiano`)** *(Default)* | Uses Stavefall's embedded low-latency WASAPI piano synthesizer (`BuiltInPianoSynth`) with `CC64` sustain pedal support and **MIDI-thru**. Produces responsive piano audio out of the box for **PC Piano**, on-screen keyboard taps, `Listen` mode, and silent USB MIDI controllers. |
| **`Piano speakers (MIDI Out)` (`PianoMidiOut`)** | Sends accompaniment and metronome notes back to your digital piano's speakers or headphones. If no external MIDI output port is connected, Stavefall **automatically falls back to Built-in Piano** and displays a status notice instead of silence. Hardware echo suppression prevents MIDI-thru feedback loops on the same physical device. |
| **`PC synth (GS Wavetable)` (`GsWavetableSynth`)** | Plays audio through Windows' **Microsoft GS Wavetable Synth**. |
| **`Muted (No MIDI Out)` (`None`)** | Disables playback audio intentionally. Visual practice continues normally. |

### Computer-Keyboard Fallback (`PC Piano`) & On-Screen Keys
When no physical MIDI keyboard is connected, Stavefall turns on **PC Piano** automatically so you can play notes on your computer keyboard (or directly on the on-screen 88-key keyboard with mouse, pen, or multi-touch) through the **Built-in Piano** sound engine:
- **Two-octave layout** (default `C3–E5`). Keys are matched by **physical key position** so AZERTY, QWERTZ, and QWERTY layouts keep the same piano shape:
  - Lower row (`C3–E4`): `Z S X D C V G B H N J M , L . ; /`
  - Upper row (`C4–E5`): `Q 2 W 3 E R 5 T 6 Y 7 U I 9 O 0 P`
- **Octave shift:** Press **`PageUp`** (+1 octave) or **`PageDown`** (−1 octave).
- **Virtual sustain pedal (`CC64`):** Hold **`\`** (US Backslash; on UK/ISO/non-US keyboards, the equivalent physical key next to Enter, `#`, or **`Right Shift`**).
- **Shortcuts while PC Piano is on:** Because letter keys play notes while **PC Piano** is enabled, use **`Ctrl+R`**, **`Ctrl+W`**, and **`Ctrl+H`** instead of single-letter `R`, `W`, and `H`.

Toggle **PC Piano** anytime from the top-right title-bar flyout.

---

## 2. Troubleshooting

### (a) Device Not Listed
- **USB:** Plug the piano directly into a working PC USB port with a **data-capable** USB cable (avoid unpowered hubs or charge-only cables).
- **Bluetooth LE (BLE) MIDI:** Ensure the keyboard is paired in Windows **Settings → Bluetooth & devices**, then click **Refresh Devices** in Stavefall.
- Check Windows **Device Manager** under *Sound, video and game controllers* or *Bluetooth* to verify Windows detects the device.

### (b) Port Busy (`Port Busy (Retry)`)
- Legacy WinMM ports often allow only one application at a time (`MMSYSERR_ALLOCATED`). Close any DAW, browser WebMIDI tab, or notation editor using the port, then click **Retry MIDI Connection**.
- On Windows 10/11 systems where WinRT MIDI 1.0 (`Windows.Devices.Midi`) supports multi-client access, Stavefall prefers WinRT endpoints so ports can often be shared simultaneously, falling back cleanly to WinMM when needed.

### (c) No Sound, WASAPI Audio & Bluetooth Headphones
- Check **Playback Audio Output** in the title-bar flyout or **Settings → MIDI & Audio** (and verify **Built-in Piano Volume** and **Metronome Volume**):
  - **`Built-in Piano`** uses shared-mode Windows WASAPI (with automatic `waveOut` fallback) through your default Windows audio output device. Check Windows Volume Mixer and ensure your speakers/headphones are not muted.
  - **WASAPI Exclusive Mode conflict:** If a DAW, media player, or ASIO bridge holds your sound card in WASAPI exclusive mode, close that application (or disable *"Allow applications to take exclusive control of this device"* in Windows Sound properties) so Stavefall's shared-mode audio can open.
  - **Unplugging or switching speakers/headphones:** If you unplug USB/Bluetooth audio or switch Windows' default playback device while Stavefall is open, Built-in Piano enters standby and automatically resumes audio when a playback device becomes available again.
  - **Bluetooth headphones & headsets:** Standard Bluetooth audio typically adds **150–300 ms** of delay (run **Settings → Calibrate** or switch to wired headphones for instant response). If sound turns muffled or mono, disable the headset's *Hands-Free Telephony (HFP)* profile in Windows Sound settings so audio stays in stereo A2DP.
  - **`Piano speakers (MIDI Out)`** uses your piano's speakers/headphones—check the keyboard's volume knob and Local Control / MIDI Receive settings. (If disconnected, Stavefall auto-falls back to **Built-in Piano**.)
  - **`Muted (No MIDI Out)`** silences playback intentionally.
- Remember that in **`Wait`** or **`Play Along`** mode, Stavefall expects *you* to play the active hand(s). Enable **Auto-Play Other Hand** (under **Options**) to hear the inactive hand, or switch **Mode** to **`Listen`** to hear the full piece.

### (d) Latency / Timing Offset
- Wireless headphones, Bluetooth speakers, or some audio drivers can delay sound slightly, causing on-time notes to register as early or late.
- Most wired USB setups need no calibration (keep `0.0 ms`).
- **To calibrate:** Go to **Settings → Timing & Grading** and click **Calibrate**:
  1. Press **Start Calibration** (100 BPM: 4 lead-in beats + 8 target beats).
  2. Listen to the 4 lead-in beats, then tap any piano key (or press **`Space`** / **`Enter`** / click **Tap Beat**) cleanly on each of the 8 target beats.
  3. Stavefall filters outliers and computes your **Measured Offset** in milliseconds.
  4. Click **Save & Apply**.
- You can also enter **Audio / MIDI Latency Offset (ms)** manually (`-500.0` to `+500.0 ms`) or click **Reset**.

### (e) Diagnostic Logs & Crash Reports
- Stavefall is 100% offline and never uploads telemetry. Local diagnostic logs are stored at:
  - **Microsoft Store (MSIX) builds:** `%LOCALAPPDATA%\Packages\<PackageFamilyName>\LocalCache\Local\Stavefall\logs\`
  - **Portable / unpackaged builds:** `%LOCALAPPDATA%\Stavefall\logs\`
  - Files: `stavefall-YYYYMMDD.log` (rolling log, capped and rotated) and `crash-*.log` (written automatically on unhandled errors).
- Because MSIX desktop apps virtualize `%LOCALAPPDATA%` writes to `LocalCache\Local`, **Settings → Data & About → Open Logs** automatically resolves and opens the real physical `LocalCache\Local\Stavefall\logs` folder in Windows File Explorer when running as a packaged Store app.

### (f) Backing Up, Restoring & Migrating Between Store (MSIX) and Portable Builds
- **Microsoft Store (MSIX) vs. Portable ZIP:**
  - **File associations:** Double-clicking `.mid`, `.midi`, `.musicxml`, or `.mxl` files in Windows File Explorer is registered by the **Microsoft Store (MSIX)** package. Generic `.xml` files are intentionally excluded from OS file associations so Stavefall does not claim unrelated XML files, while remaining fully importable inside the app via **Import Song** or drag-and-drop.
  - **Separate data folders:** Store (MSIX) builds store data under `%LOCALAPPDATA%\Packages\<PackageFamilyName>\LocalCache\Local\Stavefall`, whereas Portable ZIP builds store data directly under `%LOCALAPPDATA%\Stavefall`.
  - **Migrating between builds:** Use **Export Backup** in your current build, then **Restore Backup** inside the other build—do not rely on copying files blindly into `%LOCALAPPDATA%\Stavefall` for a Store install.
- **Export Backup:** Open **Settings → Data & About → Export Backup** to save your song library (`Library`), practice history (`History`), and settings (`settings.json`) into a single `.zip` archive.
- **Restore Backup (In-App):** Open **Settings → Data & About → Restore Backup**, select your `.zip` backup file, and confirm. Stavefall validates the archive off the UI thread (up to **250 MiB** uncompressed and **10,000** entries) and atomically restores your songs, history, and settings without requiring manual file copying.
- **Manual Restore (Alternative):** Close Stavefall, extract the `.zip` contents into `%LOCALAPPDATA%\Stavefall` (for portable builds) or `%LOCALAPPDATA%\Packages\<PackageFamilyName>\LocalCache\Local\Stavefall` (for MSIX Store builds), replacing existing files, and restart Stavefall.

---

## 3. Importing & Opening Songs

### 48 Graded Starter Pieces
On first launch into an empty library, Stavefall adds **48 graded public-domain piano pieces** organized across four difficulty tiers (**Beginner**, **Elementary**, **Intermediate**, and **Advanced**)—from *Mary Had a Little Lamb* and *Ode to Joy* up to *Für Elise*, Bach's *Invention No. 1*, and Chopin's *Waltz Op. 64 No. 2*. Delete any pieces you do not want; they will not be re-added.

### Supported Formats & Import Methods
Stavefall supports:
- **Standard MIDI Files:** `.mid`, `.midi` (Type 0 or Type 1; supports UTF-8 and Latin-1 track titles such as *Für Elise*, plus `CC64` sustain pedal events).
- **MusicXML Scores:** `.musicxml`, compressed `.mxl`, and MusicXML `.xml` (including key/time signatures, tempo, clefs/grand-staff mapping, ties, and **`1–5` fingerings**).

You can bring songs into Stavefall in three ways:
1. **Library Import Button:** Open **Library** and click **Import Song**, then select one or more `.mid`, `.midi`, `.musicxml`, `.mxl`, or `.xml` files.
2. **Drag and Drop:** Drag and drop supported MIDI or MusicXML files directly onto the Stavefall window from File Explorer.
3. **Open from File Explorer (File Associations & CLI):** Double-click `.mid`, `.midi`, `.musicxml`, or `.mxl` files associated with Stavefall (or pass a file path on the command line) to import and open the piece directly in **Practice**.

Each imported song displays its **Title**, **Duration**, **Tracks**, **Notes**, **Last Practiced** date, and **Best Score**.

### Searching, Sorting & Removing Songs
- **Instant Search:** Type in the Library search box to filter songs by title or filename in real time; press **`Esc`** (or click the clear button) to clear the filter.
- **8 Saved Sort Orders:** Sort your library by **Default Order**, **Title (A–Z)**, **Title (Z–A)**, **Recently Practiced**, **Best Score (High–Low)**, **Duration (Shortest)**, **Duration (Longest)**, or **Recently Added**. Your chosen sort order is remembered across launches.
- **Removing a Song:** Clicking **Remove** asks for confirmation before deleting the imported file, track settings, and saved auto fingerings from your library (practice history entries remain intact).

### Drum Exclusion, Size Limits & Error Handling
- **Channel 10 drums excluded:** Percussion notes on MIDI channel 10 are automatically excluded from piano practice by default, with a banner noting how many drum notes were skipped.
- **Resource limits:**
  - **MIDI imports:** **2 MiB** max file size, **256** tracks, **250,000** MIDI events, and **100,000** playable notes.
  - **MusicXML imports:** **16 MiB** max file size, **32 MiB** max uncompressed XML, and **2,048** `.mxl` ZIP entries.
  - **Backup archives:** **250 MiB** max uncompressed size and **10,000** entries.
- **Invalid or unrelated files:** Corrupted files, empty (0-byte) files, Format 2 MIDI files, non-score `.xml` files, or oversized files show a clear dismissible banner and never crash the app.

---

## 4. Practice Modes & Hand Configuration

Select a song in **Library** and click **Start Practice** (or the row Play button) to open the **Practice** workspace.

The control deck displays essentials: **Play / Pause**, **Restart**, **Stop**, **Mode**, **Hand**, **View**, **Tempo**, **Options**, and **Auto Fingering** (with an active indicator badge and setting pill when fingerings are applied). Toggle **Options** to reveal bar loops, **Speed Trainer**, **Quantization Grid**, **Count-In**, **Metronome**, **Auto-Play Other Hand**, **Note Names**, **Fingerings**, and **Fall Speed**.

### Practice Modes (`Mode`)
New users start in **`Wait`**, the easiest way to learn a new piece:
- **`Wait`:** Pauses playback at each upcoming active-hand note or chord until you press all required keys simultaneously:
  - Slightly early anticipated notes pressed just before the beat count cleanly toward the upcoming chord.
  - Block chords require all chord notes to be held together before advancing.
  - Re-striking an already-satisfied key inside the same Wait chord refreshes the hold without a wrong-note penalty.
- **`Play Along`:** Keeps steady time at your chosen tempo and grades every note you play on the active hand(s). Wrong or extra keys count against accuracy without stopping playback.
  - **Play-Mode Start Readiness:** By default, Play Along waits for your first expected key or chord (**`Wait for first key`**) when starting or resuming so you never feel rushed; in **Settings → Timing & Grading**, you can switch to **`Ready countdown`** (`0–10 s`, default `3 s`).
  - **Mid-Song Pause Rewind:** Pausing mid-song in Play Along automatically rewinds to the start of the last active-hand note or chord at or before the pause point so you can play missed keys cleanly on resume.
- **`Listen`:** Plays the full piece (including `CC64` sustain pedal) through your selected output while you watch the falling notes or sheet music.

### Hands, Track Assignment & Pitch Split
- **Hand (`Both`, `Right`, `Left`):** Practice both hands together or isolate one hand.
- **Auto-Play Other Hand** (under **Options**): Plays the inactive hand automatically when practicing `Right` or `Left` alone.
- **Song Setup (in Library inspector):**
  - **Multi-track songs:** Tracks are assigned automatically by pitch, and you can reassign any track to **`Right`**, **`Left`**, or **`Ignored`**.
  - **Single-track songs:** Adjust **Single-Track Pitch Split** (`21` A0 – `108` C8, default `C4 (MIDI 60)`).

### Transport, Tempo, Count-In & Metronome
- **Play / Pause / Restart / Stop:** Control playback cleanly; **Stop** sends per-note `NoteOff` and resets sustain (`CC64 = 0`) so notes never hang.
- **Tempo (`-5%` / Slider / `+5%`):** Adjust speed from **`25%`** to **`150%`** without interrupting playback.
- **Count-In & Metronome** (under **Options**): One-bar count-in and visual beat pulse + audible metronome click.

---

## 5. Sections, Loops & Speed Trainer

### Selecting a Loop Section
- **On the top timeline:** Hold **`Shift+Drag`**, **right-drag**, or **touch/pen press-and-hold (0.4 s)** across the timeline to select a bar range. Left-click or drag to seek anywhere.
- **In Options:** Check **Loop**, set start and end bar numbers, or press **`[`** and **`]`** while playing to mark the current bar. Click **Clear** to exit the loop.
- **From Post-Run Summary:** After finishing a run with mistakes, click **Loop this bar** to automatically enable a loop on your highest-mistake bar and seek straight to it.

### Speed Trainer
Enable **Speed Trainer** (under **Options**) to build speed automatically over a looped section:
1. Set **Start %** (`25%`–`100%`) and **Goal %** accuracy (`1%`–`100%`, default `90%`).
2. Each time you complete a loop pass at or above your Goal accuracy, Stavefall raises the tempo by **`+5%`** automatically until you reach **`100%`**.

---

## 6. Reading Scores & Tracking Progress

### Live Feedback & Timing Windows
While practicing in **`Play Along`** or **`Wait`** mode:
- The Practice header displays your current **Combo** and running **Accuracy**.
- Every colour cue pairs with a shape (WCAG 1.4.1):

  | Feedback | Falling Notes & Keyboard | Sheet Music |
  |---|---|---|
  | Note to play now (`Wait`) | Amber ring on the key | Amber ring around the notehead |
  | Note held or hit | Dot on held key in `Wait`; outlined hit block | Green glow behind the notehead |
  | Missed note | Red cross on the block | Slashed red ring around the notehead |
  | Wrong key | Red cross on and above the key | Red cross on the staff |

- Default grading windows (after subtracting your **Latency** offset):
  - **Perfect:** ±50 ms (weight 1.0)
  - **Good:** ±100 ms (weight 0.75)
  - **OK:** ±150 ms (weight 0.5)
  - **Miss:** outside ±150 ms (weight 0.0)

### Post-Run Summary & Progress Page
- Finishing a graded run opens the **Run Complete** overlay with **Overall Accuracy**, **Max Combo**, **Perfect / Good / OK / Missed / Wrong** counts, **Bars to Practice Next**, and actions for **Practice Again**, **Loop this bar** (when mistakes occurred), **View Progress**, **Back to Library**, and **Close**.
- Open the **Progress** workspace anytime to filter by song, practice mode (**All Modes**, **Play Along**, **Wait Mode**), or section scope (**All Sections**, **Full Song**, **Loops Only**), inspect KPI cards, review **Mistake Hotspots** (with one-click **Practice Bar** to jump straight into a bar loop), check the **Accuracy Trend** chart, browse **Run History**, or click **Export CSV** for spreadsheets.

---

## 7. Sheet Music, Fingerings & Split View

Use the **View** dropdown in Practice to switch layouts live:
- **`Falling Notes`:** Full-height falling blocks above the interactive 88-key keyboard (supports mouse, pen, and multi-touch glissando), with bar lines, optional note names, and optional **`1–5` fingerings**.
- **`Sheet Music`:** Grand staff (Treble + Bass) engraved with the **Bravura** SMuFL music font, displaying key signatures (including cancellation naturals on key changes and minor-key enharmonic spelling), time signatures, stems, beams, rests, barline ties, **`1–5` fingerings** (from MusicXML or **Auto Fingering**), a moving playback cursor, and WCAG AA high-contrast pitch labels. Drag or `Shift+Wheel` to pan; pinch or `Ctrl+Wheel` to zoom.
- **`Split View`:** Grand-staff sheet music on top with a draggable divider above falling notes and the 88-key keyboard.

Use the **Grid** dropdown under **Options** (`1/4`, `1/8`, `1/16` default, `1/32`) to control rhythmic quantization snapping.

### Auto Fingering (Offline, Powered by PianoPlayer)
Click **Auto Fingering** in the Practice toolbar (or press **`Ctrl+Shift+F`** in Practice or Library) to generate ergonomic `1–5` piano fingerings for any MIDI or MusicXML song completely offline:
- **Quick Generate:** Click the **Auto Fingering** button to compute fingerings immediately with your saved default hand size, search depth, and **Default Hands to Finger** setting. Original MusicXML fingerings are preserved as anchors when running fresh, while re-running updates previous auto-generated fingerings cleanly when your settings change.
- **Live Status Badge & Diff Feedback:** Once applied, **Show Fingerings (1–5)** turns on automatically, the Practice toolbar displays an active indicator dot and setting pill (e.g., `Hand M · Auto`), and an informational banner reports how many notes were applied or updated with one-click **Undo**.
- **Configure Auto Fingering (`Ctrl+Shift+F`):** Choose from **7 hand sizes** (`XXS`–`XXL`), target **Both Hands**, **Right Hand Only**, or **Left Hand Only**, choose **Keep existing as anchors** or **Replace all**, and under **Advanced Options** set lookahead **Search Depth** (`Auto` or `5–9` notes) and **Whole song** or **Bar range**. Your last-applied Hand Size, Search Depth, and Hand Scope sync bidirectionally with **Settings → Auto Fingering**.
- **Visibility, Undo & Persistence:** Toggle **Show Fingerings (1–5)** from the **Auto Fingering** menu or **Options** drawer to show/hide finger numbers on both Sheet Music and Falling Notes simultaneously. Generated fingerings persist per song alongside one-click **Undo**, **Clear Fingerings**, and **Restore Original MusicXML Fingerings**.

---

## 8. Settings & Localization

Open **Settings** from the left navigation rail to configure:

| Section | Setting | Default & Notes |
|---|---|---|
| **MIDI & Audio** | **MIDI Input Device** | Last used, or connected physical keyboard (virtual loopback ports filtered) |
| | **Playback Output Mode** | **`Built-in Piano`** (`BuiltInPiano`, `PianoMidiOut`, `GsWavetableSynth`, `None`) |
| | **MIDI Output Port** | Physical MIDI Out port when `PianoMidiOut` is selected |
| | **Built-in Piano & Metronome Volume** | Independent playback loudness sliders for the built-in piano synth and metronome |
| | **MIDI Thru** | Enabled (`true`) — routes live input to local synth with echo suppression |
| | **Device Discovery** | **Refresh Devices** & **Retry Connection** |
| **Timing & Grading** | **Audio / MIDI Latency Offset (ms)** | `0.0 ms` (`-500.0` to `+500.0 ms`) + **Calibrate** / **Reset** |
| | **Timing Tolerance Windows (ms)** | **Perfect** `50 ms`, **Good** `100 ms`, **OK** `150 ms` |
| | **Play-Mode Start Readiness** | **`Wait for first key`** (default) or **`Ready countdown`** (`0–10 s`, default `3 s`) |
| **Appearance & Display** | **App Theme** | `System` (`System`, `Light`, `Dark`) |
| | **Interface Text Size** | Follows Windows Accessibility text scaling or selected interface scale |
| | **Display Language** | System default or explicit locale (`en-US`, `zh-CN`, `ja-JP`, `ko-KR`, `es-ES`, `fr-FR`, `de-DE`, and `ar-SA` RTL) |
| | **Default Fall Speed** | `1.00x` (`0.25x`–`4.00x`) |
| | **Note Names** | On (`true`) |
| | **Default Single-Track Split Point** | `C4 (MIDI 60)` (`21` A0 – `108` C8) |
| **Auto Fingering** | **Show Fingerings (1–5)** | Controls default fingering display on Sheet Music and Falling Notes |
| | **Default Hand Size** | `M` (`XXS`–`XXL`), synced bidirectionally with Auto Fingering |
| | **Default Search Depth** | `Auto` (`Auto`, `5–9` notes), synced bidirectionally |
| | **Default Hands to Finger** | `Both Hands` (`Both Hands`, `Right Hand Only`, `Left Hand Only`), synced bidirectionally |
| **Hand Colors** | **Right Hand / Left Hand Color** | `#2563EB` / `#16A34A` (custom hex or preset chips) |
| **Data & About** | **Backup, Logs & Reset** | **Export Backup**, **Restore Backup**, **Open Logs**, **Reset Defaults** (confirmed via dialog; preserves starter-song preference so deleted starters are not re-added) |
| | **About Stavefall** | App version, active MIDI backend (`WinRT + WinMM`), **Privacy Policy**, **Help & Support**, **GitHub Repository**, and **Third-Party Notices** |

**Windows Contrast Themes:** When a Windows contrast theme is enabled, Stavefall automatically adopts system contrast palette colors across all Fluent 2 surfaces and Skia canvases, keeping WCAG AA contrast and shape cues intact.

---

## 9. Keyboard Shortcuts & Accessibility

Press **`F1`** or **`?`** (`Shift+/`) anywhere in Stavefall to open the localized Shortcuts Help overlay.

### Practice, Library & Modal Shortcuts

| Key | Action | Notes |
|---|---|---|
| `Space` | Play / Pause | Also taps the beat during active Latency Calibration (without restarting) |
| `Ctrl+R` (or `R`) | Restart from start / loop | Use `Ctrl+R` when **PC Piano** is enabled |
| `[` / `]` | Set loop start / end bar | Marks loop range at the current bar |
| `+` / `=` / `-` | Tempo `+5%` / `-5%` | Works with top-row `=`/`+`/`-` and Numpad `+`/`-`; clamped `25%–150%` |
| `Ctrl+W` (or `W`) | Toggle `Wait` vs `Play Along` | Use `Ctrl+W` when **PC Piano** is enabled |
| `Ctrl+H` (or `H`) | Cycle hand (`Both` → `Right` → `Left`) | Use `Ctrl+H` when **PC Piano** is enabled |
| `Ctrl+Shift+F` | Open Auto Fingering dialog | Works in Practice and Library workspaces |
| `PageUp` / `PageDown` / `Home` / `End` / `Up` / `Down` | Scroll modal dialogs | Scrolls active modal content even when footer buttons have focus |
| `F1` or `?` | Toggle Shortcuts Help | Available in all workspaces |
| `Esc` | Close active overlay / dialog, or clear Library search | Dismisses Help, Calibration, Post-Run Summary, or active Library search text |
| `Space` or `Enter` | Tap beat (Calibration active) | Recorded with key-repeat suppression |

### Accessibility
- Custom localized **UI Automation (`AutomationPeer`)** providers expose live state across all 8 languages on all four Skia canvases (**Falling Notes**, **Sheet Music**, **Timeline**, and **Accuracy Chart**), alongside localized tooltips, `LiveSetting` announcements, and distinct per-song Play button names in **Library**.
- **Culture & RTL Support:** Numeric, percentage, and date displays adapt to the active locale, and RTL languages (such as Arabic `ar-SA`) mirror the navigation shell and dialogs cleanly while keeping musical staff notation and physical keyboard keycaps left-to-right.
