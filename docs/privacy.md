---
title: Privacy policy
permalink: /privacy/
---

# Stavefall privacy policy

Effective 2 December 2026.

Stavefall is an offline piano practice app for Windows. **It does not collect, send or sell any personal data.** It has no accounts, no advertising, no analytics and no telemetry, and it makes no network connections of its own.

## What Stavefall stores, and where

Everything Stavefall saves stays on your PC, in your Windows user profile:

| What | Why |
| --- | --- |
| Settings (`settings.json`): chosen MIDI devices, latency offset, theme, colours, practice preferences | So the app opens the way you left it |
| Song library: copies of the MIDI files you import, plus `library.json` with titles and track choices | So you can practise them again |
| Practice history (`runs.json`): scores and accuracy per practice run | To show your progress |
| Diagnostic logs and crash reports (`logs\`): app version, Windows version, MIDI device names, song file names, error details | So you can send them to us if something goes wrong |

When installed from the Microsoft Store, these files live in the app's private storage under `%LOCALAPPDATA%\Packages\`, and Windows deletes them when you uninstall Stavefall. Other builds use `%LOCALAPPDATA%\Stavefall`.

Logs are rotated automatically and capped in size. Stavefall never uploads them; you choose whether to attach them to a support request (Settings > About > Open log folder).

## Links that open your browser

The **Privacy policy** and **Help and support** buttons open pages on `dalaboompa.github.io` in your web browser. GitHub hosts those pages under its own [privacy statement](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement).

## Microsoft Store

If you get Stavefall from the Microsoft Store, Microsoft handles the download and any purchase under the [Microsoft Privacy Statement](https://privacy.microsoft.com/privacystatement). Depending on your Windows diagnostic settings, Microsoft may share anonymous crash and usage counts with developers through Partner Center; this does not include your songs, settings or history.

## Children

Stavefall is suitable for all ages. Because it collects no personal data from anyone, it collects none from children.

## Changes and contact

If this policy changes, the new version will be published here with a new effective date. Questions: open an issue at [github.com/dalaboompa/stavefall/issues](https://github.com/dalaboompa/stavefall/issues).
