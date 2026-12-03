# Microsoft Store listing: Stavefall 1.0

Text to paste into Partner Center (**Store listings > English (United States)**). Character limits are Partner
Center's. Everything here matches what the app does today; update this file with the app, not after it.

## Product name

Stavefall

## Short description (up to 1,000 characters)

Learn piano with your own USB keyboard. Notes fall onto an on-screen keyboard and the sheet music scrolls with you.
Wait mode pauses until you play the right keys, so you learn at your own pace. Starts with eight graded songs and works
fully offline.

## Description (up to 10,000 characters)

Stavefall helps you learn to play piano on a real keyboard. Plug in a USB MIDI keyboard or digital piano, pick a song
and play along: notes fall towards an 88-key keyboard on screen, and the sheet music above follows every note.

**Learn at your own pace**
- **Wait mode** stops the song until you play the right keys, so you never fall behind. New users start here.
- Practise one hand at a time, then both. The other hand can play itself.
- Slow the tempo down, loop the bars you find hard, and let the Speed Trainer raise the tempo as you get them right.

**See what you play**
- Falling notes, sheet music, or both at once.
- Every note is graded Perfect, Good, OK or Miss, with a combo and accuracy shown as you play.
- Misses, wrong keys and the keys to play next are marked by shape as well as colour.

**Start right away**
- Eight starter songs, easiest first: Mary Had a Little Lamb, Twinkle Twinkle Little Star, Ode to Joy, Jingle Bells,
  Minuet in G, Greensleeves, Bach's Prelude in C (simplified) and the opening of Für Elise.
- Import any Type 0 or Type 1 MIDI file by dragging it onto the window.

**Track your progress**
- Every run is saved: accuracy over time, personal bests, and the bars with the most mistakes.
- Export your practice history as CSV, or back up your songs, history and settings in one file.

**Private and offline**
- No account, no subscription, no ads. Stavefall never connects to the internet and collects no data.

**Accessible**
- Follows Windows light, dark and contrast themes and the Windows text size.
- Keyboard shortcuts for every practice action, screen-reader names on controls, and touch support.

No keyboard yet? Turn on **PC Piano** and play two octaves on your computer keyboard.

## What's new in this version (up to 1,500 characters)

First release.

## Product features (up to 20, each up to 200 characters)

1. Falling notes onto an 88-key keyboard, with sheet music that scrolls as you play
2. Wait mode: the song waits until you play the right keys
3. Practise the right hand, the left hand, or both
4. Tempo from 25 % to 150 %, bar loops and a Speed Trainer
5. Perfect / Good / OK / Miss grading with combo and accuracy
6. Eight graded starter songs, from Mary Had a Little Lamb to Für Elise
7. Imports Type 0 and Type 1 MIDI files
8. Practice history, personal bests and accuracy chart
9. Works with any class-compliant USB MIDI keyboard or digital piano
10. PC Piano: play on your computer keyboard when no piano is connected
11. Fully offline: no account, no ads, no data collection
12. Light, dark and Windows contrast themes; follows the Windows text size

## Screenshots (1920 x 1080)

Generate them on Windows so they use the Windows fonts:

```powershell
$env:STAVEFALL_STORE_SCREENSHOTS_DIR = "$PWD\artifacts\store-screenshots"
dotnet test tests\Stavefall.E2E.Tests -c Release --filter Category=StoreScreenshots
```

| File | Caption (up to 200 characters) |
|---|---|
| `01-library.png` | Start with eight graded songs, or import your own MIDI files. |
| `02-falling-notes.png` | Notes fall onto the keyboard; every note you play is graded. |
| `03-wait-mode.png` | Wait mode pauses until you play the right keys. |
| `04-sheet-music.png` | Read along: the sheet music marks hits, misses and wrong notes. |
| `05-progress.png` | Watch your accuracy grow and find the bars that need work. |

## Search terms (up to 7)

piano, learn piano, piano lessons, MIDI keyboard, sheet music, falling notes, piano practice

## Additional system requirements

- **Recommended:** a USB MIDI keyboard or digital piano (class compliant; no driver needed on Windows 10/11).
- **Minimum:** Windows 10 version 1809 or later, x64 or ARM64. Input: keyboard and mouse, or touch.

## Category

Music (Education also fits; Partner Center takes one primary category).

## Age rating (IARC questionnaire)

The answers that apply to Stavefall: no violence, fear, sexual content, language, controlled substances or gambling; no
user-to-user communication or user-generated content shared with others; no location sharing; no in-app purchases;
no unrestricted internet access. This should give the lowest rating (for example, PEGI 3 / ESRB Everyone).

## URLs

- Privacy policy: https://dalaboompa.github.io/stavefall/privacy/ (from `docs/privacy.md`, after GitHub Pages is on)
- Website: https://github.com/dalaboompa/stavefall
- Support: https://dalaboompa.github.io/stavefall/support/

## Copyright

© 2026 Stavefall Contributors. Starter song melodies are in the public domain; their arrangements are part of
Stavefall.

## Decided by you in Partner Center

- Price and free trial
- Markets
- Publisher display name (also in `packaging/msix/identity.json`)
