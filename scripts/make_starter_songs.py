#!/usr/bin/env python3
"""Writes the Stavefall starter songs as Type 1 MIDI files.

The melodies are public domain. The arrangements (right-hand melody, a slow left hand) were written for Stavefall
and are covered by the project licence. Run from the repository root:

    python3 scripts/make_starter_songs.py

The files are written to src/Stavefall.App/Assets/StarterSongs/, where the app embeds them. The script is
deterministic: running it again reproduces the same bytes.
"""
import os
import struct

PPQ = 480
OUT_DIR = os.path.join("src", "Stavefall.App", "Assets", "StarterSongs")
NOTE_OFFSETS = {"C": 0, "D": 2, "E": 4, "F": 5, "G": 7, "A": 9, "B": 11}
LENGTHS = {"w": 4.0, "h.": 3.0, "h": 2.0, "q.": 1.5, "q": 1.0, "e.": 0.75, "e": 0.5, "s": 0.25}


def pitch(name):
    """'C4' -> 60, 'F#4' -> 66, 'Bb3' -> 58."""
    letter, rest = name[0], name[1:]
    shift = 0
    while rest and rest[0] in "#b":
        shift += 1 if rest[0] == "#" else -1
        rest = rest[1:]
    return 12 * (int(rest) + 1) + NOTE_OFFSETS[letter] + shift


def parse(voice):
    """'E4:q D4:q r:h C4+E4+G4:w' -> [(pitches, beats)]; bars are separated by '|' for readability."""
    events = []
    for token in voice.replace("|", " ").split():
        notes, length = token.split(":")
        events.append(([] if notes == "r" else [pitch(n) for n in notes.split("+")], LENGTHS[length]))
    return events


def varlen(value):
    out = [value & 0x7F]
    value >>= 7
    while value:
        out.insert(0, (value & 0x7F) | 0x80)
        value >>= 7
    return bytes(out)


def meta(kind, data):
    return bytes([0xFF, kind]) + varlen(len(data)) + data


def track(events):
    """events: list of (tick, order, bytes); returns an MTrk chunk."""
    body, last = b"", 0
    for tick, _, data in sorted(events, key=lambda e: (e[0], e[1])):
        body += varlen(tick - last) + data
        last = tick
    body += varlen(0) + meta(0x2F, b"")
    return b"MTrk" + struct.pack(">I", len(body)) + body


def voice_track(name, channel, voice, velocity):
    events, tick = [(0, 0, meta(0x03, name.encode("ascii"))), (0, 1, bytes([0xC0 | channel, 0]))], 0
    for notes, beats in parse(voice):
        length = int(round(beats * PPQ))
        for n in notes:
            events.append((tick, 3, bytes([0x90 | channel, n, velocity])))
            # Release just before the next note so repeated notes are re-struck.
            events.append((tick + length - 10, 2, bytes([0x80 | channel, n, 0])))
        tick += length
    return track(events), tick


def write_song(file_name, title, bpm, meter, key, right, left):
    numerator, denominator = meter
    tempo = int(round(60_000_000 / bpm))
    conductor = track([
        (0, 0, meta(0x03, title.encode("latin-1"))),
        (0, 1, meta(0x58, bytes([numerator, {4: 2, 8: 3}[denominator], 24 if denominator == 4 else 12, 8]))),
        (0, 2, meta(0x59, struct.pack(">bB", *key))),
        (0, 3, meta(0x51, tempo.to_bytes(3, "big"))),
    ])
    rh, rh_end = voice_track("Right Hand", 0, right, 84)
    lh, lh_end = voice_track("Left Hand", 1, left, 64)
    assert rh_end == lh_end, f"{title}: hands differ in length ({rh_end} vs {lh_end} ticks)"
    bar = PPQ * 4 * numerator // denominator
    assert rh_end % bar == 0, f"{title}: does not end on a bar line"
    data = b"MThd" + struct.pack(">IHHH", 6, 1, 3, PPQ) + conductor + rh + lh
    with open(os.path.join(OUT_DIR, file_name), "wb") as f:
        f.write(data)
    return rh_end // bar


C_MAJOR, G_MAJOR, A_MINOR = (0, 0), (1, 0), (0, 1)

SONGS = [
    ("1. Mary Had a Little Lamb.mid", "Mary Had a Little Lamb", 100, (4, 4), C_MAJOR,
     "E4:q D4:q C4:q D4:q | E4:q E4:q E4:h | D4:q D4:q D4:h | E4:q G4:q G4:h |"
     "E4:q D4:q C4:q D4:q | E4:q E4:q E4:q E4:q | D4:q D4:q E4:q D4:q | C4:w",
     "C3:w | C3:w | G2:w | C3:w | C3:w | C3:w | G2:w | C3:w"),

    ("2. Twinkle Twinkle Little Star.mid", "Twinkle Twinkle Little Star", 96, (4, 4), C_MAJOR,
     "C4:q C4:q G4:q G4:q | A4:q A4:q G4:h | F4:q F4:q E4:q E4:q | D4:q D4:q C4:h |"
     "G4:q G4:q F4:q F4:q | E4:q E4:q D4:h | G4:q G4:q F4:q F4:q | E4:q E4:q D4:h |"
     "C4:q C4:q G4:q G4:q | A4:q A4:q G4:h | F4:q F4:q E4:q E4:q | D4:q D4:q C4:h",
     "C3:w | F2:h C3:h | F2:h C3:h | G2:h C3:h |"
     "C3:h F2:h | C3:h G2:h | C3:h F2:h | C3:h G2:h |"
     "C3:w | F2:h C3:h | F2:h C3:h | G2:h C3:h"),

    ("3. Ode to Joy (Beethoven).mid", "Ode to Joy (Beethoven)", 100, (4, 4), C_MAJOR,
     "E4:q E4:q F4:q G4:q | G4:q F4:q E4:q D4:q | C4:q C4:q D4:q E4:q | E4:q. D4:e D4:h |"
     "E4:q E4:q F4:q G4:q | G4:q F4:q E4:q D4:q | C4:q C4:q D4:q E4:q | D4:q. C4:e C4:h |"
     "D4:q D4:q E4:q C4:q | D4:q E4:e F4:e E4:q C4:q | D4:q E4:e F4:e E4:q D4:q | C4:q D4:q G3:h |"
     "E4:q E4:q F4:q G4:q | G4:q F4:q E4:q D4:q | C4:q C4:q D4:q E4:q | D4:q. C4:e C4:h",
     "C3:w | G2:w | C3:w | G2:w |"
     "C3:w | G2:w | C3:w | G2:h C3:h |"
     "G2:h C3:h | G2:h C3:h | G2:h C3:h | C3:h G2:h |"
     "C3:w | G2:w | C3:w | G2:h C3:h"),

    ("4. Jingle Bells.mid", "Jingle Bells", 112, (4, 4), C_MAJOR,
     "E4:q E4:q E4:h | E4:q E4:q E4:h | E4:q G4:q C4:q. D4:e | E4:w |"
     "F4:q F4:q F4:q. F4:e | F4:q E4:q E4:q E4:e E4:e | E4:q D4:q D4:q E4:q | D4:h G4:h |"
     "E4:q E4:q E4:h | E4:q E4:q E4:h | E4:q G4:q C4:q. D4:e | E4:w |"
     "F4:q F4:q F4:q F4:q | F4:q E4:q E4:q E4:e E4:e | G4:q G4:q F4:q D4:q | C4:w",
     "C3:w | C3:w | C3:w | C3:w |"
     "F2:w | C3:w | D3:h G2:h | G2:w |"
     "C3:w | C3:w | C3:w | C3:w |"
     "F2:w | C3:w | G2:w | C3:w"),

    ("5. Minuet in G (Petzold).mid", "Minuet in G (Petzold)", 104, (3, 4), G_MAJOR,
     "D5:q G4:e A4:e B4:e C5:e | D5:q G4:q G4:q | E5:q C5:e D5:e E5:e F#5:e | G5:q G4:q G4:q |"
     "C5:q D5:e C5:e B4:e A4:e | B4:q C5:e B4:e A4:e G4:e | F#4:q G4:e A4:e B4:e G4:e | A4:h. |"
     "D5:q G4:e A4:e B4:e C5:e | D5:q G4:q G4:q | E5:q C5:e D5:e E5:e F#5:e | G5:q G4:q G4:q |"
     "C5:q D5:e C5:e B4:e A4:e | B4:q C5:e B4:e A4:e G4:e | A4:q B4:e A4:e G4:e F#4:e | G4:h.",
     "G3:h. | B3:h. | C4:h. | B3:h. |"
     "A3:h. | G3:h. | D3:h. | D3:h. |"
     "G3:h. | B3:h. | C4:h. | B3:h. |"
     "A3:h. | G3:h. | D3:h. | G2:h."),

    ("6. Greensleeves.mid", "Greensleeves", 90, (3, 4), A_MINOR,
     "r:h A4:q | C5:h D5:q | E5:q. F5:e E5:q | D5:h B4:q | G4:q. A4:e B4:q |"
     "C5:h A4:q | A4:q. G#4:e A4:q | B4:h G#4:q | E4:h A4:q |"
     "C5:h D5:q | E5:q. F5:e E5:q | D5:h B4:q | G4:q. A4:e B4:q |"
     "C5:q. B4:e A4:q | G#4:q. F#4:e G#4:q | A4:h.",
     "r:h. | A2:h. | C3:h. | G2:h. | E2:h. |"
     "A2:h. | E2:h. | E2:h. | E2:h. |"
     "A2:h. | C3:h. | G2:h. | E2:h. |"
     "A2:h. | E2:h. | A2:h."),

    ("7. Prelude in C (Bach, simplified).mid", "Prelude in C (Bach, simplified)", 66, (4, 4), C_MAJOR,
     "G4:e C5:e E5:e C5:e G4:e C5:e E5:e C5:e | A4:e D5:e F5:e D5:e A4:e D5:e F5:e D5:e |"
     "G4:e D5:e F5:e D5:e G4:e D5:e F5:e D5:e | G4:e C5:e E5:e C5:e G4:e C5:e E5:e C5:e |"
     "A4:e E5:e A5:e E5:e A4:e E5:e A5:e E5:e | F#4:e A4:e D5:e A4:e F#4:e A4:e D5:e A4:e |"
     "G4:e D5:e G5:e D5:e G4:e D5:e G5:e D5:e | E4:e G4:e C5:e G4:e E4:e G4:e C5:e G4:e |"
     "D4:e F4:e B4:e F4:e D4:e F4:e B4:e F4:e | C4+E4+G4:w",
     "C3:h E3:h | C3:h D3:h | B2:h D3:h | C3:h E3:h | C3:h E3:h |"
     "C3:h D3:h | B2:h D3:h | B2:h C3:h | G2:h B2:h | C3:w"),

    ("8. F\u00fcr Elise (Beethoven, opening).mid", "F\u00fcr Elise (Beethoven, opening)", 60, (3, 8), A_MINOR,
     "r:q E5:s D#5:s | E5:s D#5:s E5:s B4:s D5:s C5:s | A4:e r:s C4:s E4:s A4:s | B4:e r:s E4:s G#4:s B4:s |"
     "C5:e r:s E4:s E5:s D#5:s | E5:s D#5:s E5:s B4:s D5:s C5:s | A4:e r:s C4:s E4:s A4:s |"
     "B4:e r:s E4:s C5:s B4:s | A4:q.",
     "r:q. | r:q. | A2:q. | E2:q. | A2:q. | r:q. | A2:q. | E2:q. | A2:q."),
]


def main():
    os.makedirs(OUT_DIR, exist_ok=True)
    for file_name, title, bpm, meter, key, right, left in SONGS:
        bars = write_song(file_name, title, bpm, meter, key, right, left)
        print(f"{file_name}: {bars} bars")


if __name__ == "__main__":
    main()
