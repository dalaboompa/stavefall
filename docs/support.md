---
title: Help and support
permalink: /support/
---

# Stavefall help and support

## Quick fixes

**My keyboard isn't detected.**
Use a USB cable that carries data (not a charge-only cable) and plug it straight into the PC. Turn the keyboard on, then open the **MIDI & Audio Input** flyout in the top-right title bar or select **Settings > Refresh Devices**. If you connect or reconnect a USB keyboard while Stavefall is open, Stavefall automatically retries discovery (`250 ms`, `1000 ms`, `2500 ms`). Bluetooth Low Energy (BLE) MIDI keyboards are also supported via Windows MIDI Services (`WinRT`)—pair your BLE MIDI device in Windows **Settings > Bluetooth & devices** first, then click **Refresh Devices** in Stavefall.

**The badge says "Choose Your Piano".**
More than one MIDI device is connected and Stavefall did not guess which one is your keyboard. Pick your keyboard in the **MIDI Input Keyboard** list in the title-bar flyout or **Settings**; Stavefall remembers your choice. Virtual loopback ports (such as `loopMIDI` or `LoopBe`) are filtered out of automatic selection.

**The badge says "Port Busy".**
Another program is using the MIDI port exclusively (a DAW, a browser tab using Web MIDI, or a notation editor). Close the other program and select **Retry MIDI Connection**. On Windows 11 with Windows MIDI Services (`WinRT`) multi-client support, multiple apps can often share a port without contention.

**I can't hear anything.**
- Check **Playback Audio Output** in the title-bar flyout or **Settings**:
  - **`Built-in Piano` (`BuiltInPiano`)** is the default and plays responsive piano audio directly through your PC speakers or headphones—for PC Piano, virtual keyboard taps, MIDI controller input (MIDI-thru), and `Listen` mode—with no external synthesizer or configuration required.
  - **`Piano speakers (MIDI Out)` (`PianoMidiOut`)** sends notes to your connected digital piano; if no external MIDI output port is open, Stavefall automatically falls back to **Built-in Piano** and shows a status notice.
  - **`PC synth (GS Wavetable)` (`GsWavetableSynth`)** plays through Microsoft GS Wavetable Synth.
  - **`Muted (No MIDI Out)` (`None`)** disables playback audio intentionally.
- In `Wait` or `Play Along` mode, Stavefall waits for or grades *your* active hand; turn on **Auto-Play Other Hand** (under **Options**) to hear the opposite hand, or switch **Mode** to **`Listen`** to hear the full piece.

**Notes are graded as late or early when I'm on time.**
Wireless headphones and some PC audio drivers add delay. Go to **Settings > Timing & Grading** and select **Calibrate**, or use wired headphones.

**How do I restore a backup?**
Open **Settings > Data & About > Restore Backup**, choose your exported `.zip` backup archive, and confirm. Stavefall validates and restores your settings, song library, and practice history safely in the background.

More detail is in the [User Guide](https://github.com/dalaboompa/stavefall/blob/main/docs/USER_GUIDE.md).

## Report a problem

Open an issue at [github.com/dalaboompa/stavefall/issues](https://github.com/dalaboompa/stavefall/issues) and include:

1. Your Stavefall version (**Settings > About Stavefall**).
2. Your Windows version and your keyboard model (USB or BLE MIDI).
3. What you did, what you expected, and what happened.
4. If the app crashed or misbehaved, the newest files from **Settings > Data & About > Open Logs**. Read them first if you like: they contain device and song file names but no other personal data. (On Microsoft Store builds, **Open Logs** automatically opens the real physical `LocalCache\Local\Stavefall\logs` directory.)

See the [privacy policy](../privacy/) for what Stavefall stores.
