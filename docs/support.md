---
title: Help and support
permalink: /support/
---

# Stavefall help and support

## Quick fixes

**My keyboard isn't detected.**
Use a USB cable that carries data (not a charge-only cable) and plug it straight into the PC. Turn the keyboard on, then open the **In:** list at the top of Stavefall or select **Settings > Refresh Devices**. Bluetooth MIDI is not supported yet.

**The badge says "Choose Your Piano".**
More than one MIDI device is connected and Stavefall did not guess which one is your keyboard. Pick it in the **In:** list; Stavefall remembers it.

**The badge says "Port Busy".**
Another program is using the keyboard (a DAW, a browser tab using Web MIDI, a notation editor). Close it and select **Retry**. On up-to-date Windows 11, several apps can share a keyboard and this rarely happens.

**I can't hear anything.**
Check the **Out:** list at the top. `PianoMidiOut` plays through your keyboard's speakers or headphones; `GsWavetableSynth` plays through the PC. In `Wait` and `PlayAlong` you play the practised hand yourself; switch **Mode** to `Listen` to hear the whole song.

**Notes are graded as late or early when I'm on time.**
Wireless headphones and some audio drivers add delay. Go to **Settings > Latency & Grading Timing Windows** and select **Calibrate...**, or use wired headphones plugged into your keyboard.

More detail is in the [User Guide](https://github.com/dalaboompa/stavefall/blob/main/docs/USER_GUIDE.md).

## Report a problem

Open an issue at [github.com/dalaboompa/stavefall/issues](https://github.com/dalaboompa/stavefall/issues) and include:

1. Your Stavefall version (Settings > About).
2. Your Windows version and your keyboard model.
3. What you did, what you expected and what happened.
4. If the app crashed or misbehaved, the newest files from **Settings > About > Open log folder**. Read them first if you like: they contain device and song file names but no other personal data.

See the [privacy policy](../privacy/) for what Stavefall stores.
