#!/usr/bin/env python3
"""Writes the 48 graded Stavefall starter songs as Type 1 MIDI files.

The melodies and excerpts are public domain. The arrangements (right-hand melody/part,
left-hand accompaniment/bass, cleanly separated for single-hand or two-hand practice)
were written for Stavefall and are covered by the project licence. Run from the repository root:

    python scripts/make_starter_songs.py

The files are written to src/Stavefall.App/Assets/StarterSongs/, where the app embeds them.
The script is deterministic: running it again reproduces the same bytes.
"""
import os
import struct

PPQ = 480
OUT_DIR = os.path.join("src", "Stavefall.App", "Assets", "StarterSongs")
NOTE_OFFSETS = {"C": 0, "D": 2, "E": 4, "F": 5, "G": 7, "A": 9, "B": 11}
LENGTHS = {
    "w": 4.0,
    "h.": 3.0,
    "h": 2.0,
    "q.": 1.5,
    "q": 1.0,
    "e.": 0.75,
    "e": 0.5,
    "s.": 0.375,
    "s": 0.25,
    "t": 0.125,
}

# Key signatures: (fifths, is_minor)
C_MAJOR, G_MAJOR, D_MAJOR, A_MAJOR, E_MAJOR = (0, 0), (1, 0), (2, 0), (3, 0), (4, 0)
F_MAJOR, BB_MAJOR, EB_MAJOR, AB_MAJOR, DB_MAJOR = (-1, 0), (-2, 0), (-3, 0), (-4, 0), (-5, 0)
A_MINOR, E_MINOR, B_MINOR, FS_MINOR, CS_MINOR = (0, 1), (1, 1), (2, 1), (3, 1), (4, 1)
D_MINOR, G_MINOR, C_MINOR, F_MINOR = (-1, 1), (-2, 1), (-3, 1), (-4, 1)


def pitch(name):
    """'C4' -> 60, 'F#4' -> 66, 'Bb3' -> 58."""
    letter, rest = name[0], name[1:]
    shift = 0
    while rest and rest[0] in "#b":
        shift += 1 if rest[0] == "#" else -1
        rest = rest[1:]
    midi = 12 * (int(rest) + 1) + NOTE_OFFSETS[letter] + shift
    assert 21 <= midi <= 108, f"Pitch {name} ({midi}) out of piano range 21..108"
    return midi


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
    events = [(0, 0, meta(0x03, name.encode("ascii"))), (0, 1, bytes([0xC0 | channel, 0]))]
    tick = 0
    pitches = []
    for notes, beats in parse(voice):
        length = int(round(beats * PPQ))
        for n in notes:
            pitches.append(n)
            events.append((tick, 3, bytes([0x90 | channel, n, velocity])))
            # Release just before the next note so repeated notes are re-struck.
            events.append((tick + length - 10, 2, bytes([0x80 | channel, n, 0])))
        tick += length
    return track(events), tick, pitches


def write_song(file_name, title, bpm, meter, key, right, left):
    numerator, denominator = meter
    tempo = int(round(60_000_000 / bpm))
    den_pow = {2: 1, 4: 2, 8: 3, 16: 4}[denominator]
    clocks = {2: 48, 4: 24, 8: 12, 16: 6}[denominator]
    conductor = track([
        (0, 0, meta(0x03, title.encode("latin-1"))),
        (0, 1, meta(0x58, bytes([numerator, den_pow, clocks, 8]))),
        (0, 2, meta(0x59, struct.pack(">bB", *key))),
        (0, 3, meta(0x51, tempo.to_bytes(3, "big"))),
    ])
    rh, rh_end, rh_pitches = voice_track("Right Hand", 0, right, 84)
    lh, lh_end, lh_pitches = voice_track("Left Hand", 1, left, 64)
    assert rh_end == lh_end, f"{title}: hands differ in length ({rh_end} vs {lh_end} ticks)"
    bar = PPQ * 4 * numerator // denominator
    assert rh_end % bar == 0, f"{title}: length {rh_end} not divisible by bar {bar}"
    assert rh_pitches and lh_pitches, f"{title}: both hands must have notes"
    assert min(rh_pitches) > max(lh_pitches), (
        f"{title}: hands overlap (LH max {max(lh_pitches)} >= RH min {min(rh_pitches)})"
    )
    data = b"MThd" + struct.pack(">IHHH", 6, 1, 3, PPQ) + conductor + rh + lh
    with open(os.path.join(OUT_DIR, file_name), "wb") as f:
        f.write(data)
    return rh_end // bar


# 48 graded pieces: 12 Beginner (01-12), 12 Elementary (13-24), 12 Intermediate (25-36), 12 Advanced (37-48)
SONGS = [
    # --- BEGINNER (01-12) ---
    ("01. Mary Had a Little Lamb.mid", "Mary Had a Little Lamb", 100, (4, 4), C_MAJOR,
     "E4:q D4:q C4:q D4:q | E4:q E4:q E4:h | D4:q D4:q D4:h | E4:q G4:q G4:h | "
     "E4:q D4:q C4:q D4:q | E4:q E4:q E4:q E4:q | D4:q D4:q E4:q D4:q | C4:w",
     "C3:w | C3:w | G2:w | C3:w | C3:w | C3:w | G2:w | C3:w"),

    ("02. Hot Cross Buns.mid", "Hot Cross Buns", 96, (4, 4), C_MAJOR,
     "E4:h D4:h | C4:w | E4:h D4:h | C4:w | "
     "C4:q C4:q C4:q C4:q | D4:q D4:q D4:q D4:q | E4:h D4:h | C4:w",
     "C3:w | C3:w | G2:w | C3:w | "
     "C3:h E3:h | G2:h B2:h | C3:h G2:h | C3:w"),

    ("03. Au Clair de la Lune.mid", "Au Clair de la Lune", 92, (4, 4), C_MAJOR,
     "C4:q C4:q C4:q D4:q | E4:h D4:h | C4:q E4:q D4:q D4:q | C4:w | "
     "C4:q C4:q C4:q D4:q | E4:h D4:h | C4:q E4:q D4:q D4:q | C4:w | "
     "D4:q D4:q D4:q D4:q | A3:h A3:h | D4:q C4:q B3:q A3:q | G3:w | "
     "C4:q C4:q C4:q D4:q | E4:h D4:h | C4:q E4:q D4:q D4:q | C4:w",
     "C3:w | C3:h G2:h | C3:h G2:h | C3:w | "
     "C3:w | C3:h G2:h | C3:h G2:h | C3:w | "
     "G2:w | D3:w | G2:h D3:h | G2:w | "
     "C3:w | C3:h G2:h | C3:h G2:h | C3:w"),

    ("04. Twinkle Twinkle Little Star.mid", "Twinkle Twinkle Little Star", 96, (4, 4), C_MAJOR,
     "C4:q C4:q G4:q G4:q | A4:q A4:q G4:h | F4:q F4:q E4:q E4:q | D4:q D4:q C4:h | "
     "G4:q G4:q F4:q F4:q | E4:q E4:q D4:h | G4:q G4:q F4:q F4:q | E4:q E4:q D4:h | "
     "C4:q C4:q G4:q G4:q | A4:q A4:q G4:h | F4:q F4:q E4:q E4:q | D4:q D4:q C4:h",
     "C3:w | F2:h C3:h | F2:h C3:h | G2:h C3:h | "
     "C3:h F2:h | C3:h G2:h | C3:h F2:h | C3:h G2:h | "
     "C3:w | F2:h C3:h | F2:h C3:h | G2:h C3:h"),

    ("05. Ode to Joy (Beethoven).mid", "Ode to Joy (Beethoven)", 100, (4, 4), C_MAJOR,
     "E4:q E4:q F4:q G4:q | G4:q F4:q E4:q D4:q | C4:q C4:q D4:q E4:q | E4:q. D4:e D4:h | "
     "E4:q E4:q F4:q G4:q | G4:q F4:q E4:q D4:q | C4:q C4:q D4:q E4:q | D4:q. C4:e C4:h | "
     "D4:q D4:q E4:q C4:q | D4:q E4:e F4:e E4:q C4:q | D4:q E4:e F4:e E4:q D4:q | C4:q D4:q G3:h | "
     "E4:q E4:q F4:q G4:q | G4:q F4:q E4:q D4:q | C4:q C4:q D4:q E4:q | D4:q. C4:e C4:h",
     "C3:w | G2:w | C3:w | G2:w | "
     "C3:w | G2:w | C3:w | G2:h C3:h | "
     "G2:h C3:h | G2:h C3:h | G2:h C3:h | C3:h G2:h | "
     "C3:w | G2:w | C3:w | G2:h C3:h"),

    ("06. Fr\u00e8re Jacques.mid", "Fr\u00e8re Jacques", 104, (4, 4), C_MAJOR,
     "C4:q D4:q E4:q C4:q | C4:q D4:q E4:q C4:q | E4:q F4:q G4:h | E4:q F4:q G4:h | "
     "G4:e A4:e G4:e F4:e E4:q C4:q | G4:e A4:e G4:e F4:e E4:q C4:q | C4:q G3:q C4:h | C4:q G3:q C4:h",
     "C3:w | C3:w | C3:h G2:h | C3:h G2:h | "
     "C3:h C3:h | C3:h C3:h | C3:h G2:h | C3:h C3:h"),

    ("07. Lightly Row.mid", "Lightly Row", 100, (4, 4), C_MAJOR,
     "G4:q E4:q E4:h | F4:q D4:q D4:h | C4:q D4:q E4:q F4:q | G4:q G4:q G4:h | "
     "G4:q E4:q E4:h | F4:q D4:q D4:h | C4:q E4:q G4:q G4:q | C4:w | "
     "D4:q D4:q D4:q D4:q | D4:q E4:q F4:h | E4:q E4:q E4:q E4:q | E4:q F4:q G4:h | "
     "G4:q E4:q E4:h | F4:q D4:q D4:h | C4:q E4:q G4:q G4:q | C4:w",
     "C3:w | G2:w | C3:h G2:h | C3:w | "
     "C3:w | G2:w | C3:h G2:h | C3:w | "
     "G2:w | G2:w | C3:w | C3:w | "
     "C3:w | G2:w | C3:h G2:h | C3:w"),

    ("08. London Bridge Is Falling Down.mid", "London Bridge Is Falling Down", 104, (4, 4), F_MAJOR,
     "C5:q. D5:e C5:q Bb4:q | A4:q Bb4:q C5:h | G4:q A4:q Bb4:h | A4:q Bb4:q C5:h | "
     "C5:q. D5:e C5:q Bb4:q | A4:q Bb4:q C5:h | G4:h C5:h | A4:q F4:q F4:h",
     "F3:w | F3:w | C3:w | F3:w | "
     "F3:w | F3:w | C3:w | F3:w"),

    ("09. Go Tell Aunt Rhody.mid", "Go Tell Aunt Rhody", 96, (4, 4), G_MAJOR,
     "B4:h B4:q A4:q | G4:h G4:h | A4:h A4:q C5:q | B4:q A4:q G4:h | "
     "D5:h D5:q C5:q | B4:h B4:q B4:q | A4:q G4:q A4:q B4:q | G4:w | "
     "B4:h B4:q A4:q | G4:h G4:h | A4:q G4:q F#4:q A4:q | G4:w",
     "G3:w | G3:w | D3:w | G3:w | "
     "G3:w | G3:w | D3:w | G3:w | "
     "G3:w | E3:w | D3:w | G3:w"),

    ("10. Jingle Bells.mid", "Jingle Bells", 112, (4, 4), C_MAJOR,
     "E4:q E4:q E4:h | E4:q E4:q E4:h | E4:q G4:q C4:q. D4:e | E4:w | "
     "F4:q F4:q F4:q. F4:e | F4:q E4:q E4:q E4:e E4:e | E4:q D4:q D4:q E4:q | D4:h G4:h | "
     "E4:q E4:q E4:h | E4:q E4:q E4:h | E4:q G4:q C4:q. D4:e | E4:w | "
     "F4:q F4:q F4:q F4:q | F4:q E4:q E4:q E4:e E4:e | G4:q G4:q F4:q D4:q | C4:w",
     "C3:w | C3:w | C3:w | C3:w | "
     "F2:w | C3:w | D3:h G2:h | G2:w | "
     "C3:w | C3:w | C3:w | C3:w | "
     "F2:w | C3:w | G2:w | C3:w"),

    ("11. Brahms's Lullaby.mid", "Brahms's Lullaby", 80, (3, 4), F_MAJOR,
     "r:h A4:e A4:e | C5:h A4:e A4:e | C5:h A4:e C5:e | F5:q E5:q. D5:e | D5:q C5:q G4:e A4:e | "
     "Bb4:q G4:q G4:e A4:e | Bb4:h G4:e Bb4:e | E5:e D5:e C5:q E5:q | F5:h C5:e C5:e | "
     "F5:h D5:e Bb4:e | C5:h A4:e F4:e | Bb4:q C5:q D5:q | C5:h C5:e C5:e | "
     "F5:h D5:e Bb4:e | C5:h A4:e F4:e | Bb4:q A4:q G4:q | F4:h.",
     "r:h. | F3:h. | F3:h. | Bb2:h. | F3:h. | "
     "C3:h. | C3:h. | C3:h. | F3:h. | "
     "Bb2:h. | F3:h. | G3:h C3:q | F3:h. | "
     "Bb2:h. | F3:h. | C3:h. | F3:h."),

    ("12. Scarborough Fair.mid", "Scarborough Fair", 88, (3, 4), D_MINOR,
     "D4:h D4:q | A4:h A4:q | E4:q. F4:e E4:q | D4:h. | r:h A4:q | "
     "C5:h D5:q | C5:q A4:q B4:q | G4:q A4:h | A4:h. | D5:h D5:q | "
     "D5:h C5:q | A4:q. G4:e F4:q | E4:h C4:q | D4:h A4:q | G4:h F4:q | E4:h C4:q | D4:h.",
     "D3:h. | D3:h. | A2:h. | D3:h. | D3:h. | "
     "A2:h. | F2:h. | C3:h. | A2:h. | D3:h. | "
     "C3:h. | F2:h. | C3:h. | D3:h. | G2:h. | A2:h. | D3:h."),

    # --- ELEMENTARY (13-24) ---
    ("13. Minuet in G (Petzold).mid", "Minuet in G (Petzold)", 104, (3, 4), G_MAJOR,
     "D5:q G4:e A4:e B4:e C5:e | D5:q G4:q G4:q | E5:q C5:e D5:e E5:e F#5:e | G5:q G4:q G4:q | "
     "C5:q D5:e C5:e B4:e A4:e | B4:q C5:e B4:e A4:e G4:e | F#4:q G4:e A4:e B4:e G4:e | A4:h. | "
     "D5:q G4:e A4:e B4:e C5:e | D5:q G4:q G4:q | E5:q C5:e D5:e E5:e F#5:e | G5:q G4:q G4:q | "
     "C5:q D5:e C5:e B4:e A4:e | B4:q C5:e B4:e A4:e G4:e | A4:q B4:e A4:e G4:e F#4:e | G4:h.",
     "G3:h. | B3:h. | C4:h. | B3:h. | "
     "A3:h. | G3:h. | D3:h. | D3:h C3:q | "
     "B2:h. | B3:h. | C4:h. | B3:h. | "
     "A3:h. | G3:h. | D3:h D3:q | G2:h."),

    ("14. Minuet in G minor (Petzold).mid", "Minuet in G minor (Petzold)", 96, (3, 4), G_MINOR,
     "Bb4:q D5:q G4:q | A4:q F#4:q D4:q | G4:q A4:e Bb4:e C5:q | A4:h. | "
     "D5:q Bb4:q G4:q | C5:q A4:q F4:q | Bb4:q G4:e A4:e F4:q | F4:h. | "
     "Bb4:q D5:q F5:q | Eb5:q C5:q A4:q | D5:q Bb4:q G4:q | C5:q A4:q F#4:q | "
     "G4:q A4:e Bb4:e C5:q | Bb4:q A4:q G4:q | A4:q G4:q F#4:q | G4:h.",
     "G3:h. | D3:h. | G2:h C3:q | D3:h. | "
     "G3:h. | F3:h. | Bb2:h C3:q | F2:h. | "
     "Bb2:h. | C3:h. | G2:h. | D3:h. | "
     "Eb3:h C3:q | D3:h. | D3:h. | G2:h."),

    ("15. Musette in D (Bach).mid", "Musette in D (Bach)", 108, (2, 4), D_MAJOR,
     "A4:e D5:e F#4:e D5:e | A4:e D5:e F#4:e D5:e | A4:e E5:e G4:e E5:e | A4:e E5:e G4:e E5:e | "
     "A4:e F#5:e E5:e D5:e | C#5:e D5:e E5:e A4:e | B4:e C#5:e D5:e B4:e | A4:h | "
     "A4:e D5:e F#4:e D5:e | A4:e D5:e F#4:e D5:e | A4:e E5:e G4:e E5:e | A4:e E5:e G4:e E5:e | "
     "F#5:e D5:e G5:e E5:e | F#5:e D5:e E5:e C#5:e | D5:e E5:e C#5:e E5:e | D5:h",
     "D3:q A2:q | D3:q A2:q | D3:q A2:q | D3:q A2:q | "
     "D3:q F#3:q | A3:q C#3:q | E3:q E2:q | A2:h | "
     "D3:q A2:q | D3:q A2:q | D3:q A2:q | D3:q A2:q | "
     "D3:q G2:q | A2:q A2:q | D3:q A2:q | D3:h"),

    ("16. Greensleeves.mid", "Greensleeves", 90, (3, 4), A_MINOR,
     "r:h A4:q | C5:h D5:q | E5:q. F5:e E5:q | D5:h B4:q | G4:q. A4:e B4:q | "
     "C5:h A4:q | A4:q. G#4:e A4:q | B4:h G#4:q | E4:h A4:q | "
     "C5:h D5:q | E5:q. F5:e E5:q | D5:h B4:q | G4:q. A4:e B4:q | "
     "C5:q. B4:e A4:q | G#4:q. F#4:e G#4:q | A4:h.",
     "r:h. | A2:h. | C3:h. | G2:h. | E2:h. | "
     "A2:h. | E2:h. | E2:h. | E2:h. | "
     "A2:h. | C3:h. | G2:h. | E2:h. | "
     "A2:h. | E2:h. | A2:h."),

    ("17. Arabesque (Burgm\u00fcller, Op. 100 No. 2).mid", "Arabesque (Burgm\u00fcller, Op. 100 No. 2)", 112, (2, 4), A_MINOR,
     "r:h | r:h | A4:s B4:s C5:s D5:s E5:q | A4:s B4:s C5:s D5:s E5:q | "
     "F5:e E5:e D5:e C5:e | B4:q E5:q | A4:s B4:s C5:s D5:s E5:q | A4:s B4:s C5:s D5:s E5:q | "
     "F5:e D5:e B4:e G#4:e | A4:q r:q | E5:s D5:s C5:s B4:s A4:q | E5:s D5:s C5:s B4:s A4:q | "
     "G4:s A4:s B4:s C5:s D5:q | G4:s A4:s B4:s C5:s D5:q | E5:e C5:e B4:e G#4:e | A4:h",
     "A2:e E3+A3:e r:e E3+A3:e | A2:e E3+A3:e r:e E3+A3:e | A2:q E3+A3:q | A2:q E3+A3:q | "
     "D3:q F3:q | E3:q G#3:q | A2:q E3+A3:q | A2:q E3+A3:q | "
     "D3:q E3:q | A2:q r:q | C3:q E3:q | A2:q C3:q | "
     "G2:q B2:q | G2:q B2:q | C3:q E3:q | A2:h"),

    ("18. Innocence (Burgm\u00fcller, Op. 100 No. 5).mid", "Innocence (Burgm\u00fcller, Op. 100 No. 5)", 104, (3, 4), F_MAJOR,
     "A4:s Bb4:s C5:s D5:s C5:q A4:q | G4:s A4:s Bb4:s C5:s Bb4:q G4:q | F4:q A4:q C5:q | Bb4:h G4:q | "
     "A4:s Bb4:s C5:s D5:s C5:q A4:q | G4:s A4:s Bb4:s C5:s Bb4:q G4:q | F4:q A4:q G4:q | F4:h. | "
     "C5:s D5:s E5:s F5:s E5:q C5:q | D5:s E5:s F5:s G5:s F5:q D5:q | C5:q E5:q G5:q | F5:h D5:q | "
     "A4:s Bb4:s C5:s D5:s C5:q A4:q | G4:s A4:s Bb4:s C5:s Bb4:q G4:q | A4:q C5:q G4:q | F4:h.",
     "F3:q A3:q C4:q | C3:q E3:q G3:q | F3:q A3:q C4:q | C3:q E3:q G3:q | "
     "F3:q A3:q C4:q | C3:q E3:q G3:q | F3:q C3:q C3:q | F3:h. | "
     "C3:q G3:q Bb3:q | F3:q A3:q C4:q | C3:q G3:q Bb3:q | F3:q A3:q Bb3:q | "
     "F3:q A3:q C4:q | C3:q E3:q G3:q | F3:q C3:q C3:q | F3:h."),

    ("19. Pastorale (Burgm\u00fcller, Op. 100 No. 3).mid", "Pastorale (Burgm\u00fcller, Op. 100 No. 3)", 84, (6, 8), G_MAJOR,
     "r:q. r:q D5:e | B4:q G4:e D5:q B4:e | G4:q. r:q D5:e | C5:q A4:e F#4:q A4:e | G4:q. r:q D5:e | "
     "B4:q G4:e D5:q B4:e | G4:q. r:q E5:e | D5:q B4:e A4:q F#4:e | G4:q. r:q B4:e | "
     "A4:q F#4:e D5:q A4:e | B4:q G4:e D5:q B4:e | C5:q A4:e F#4:q A4:e | G4:q. r:q D5:e | "
     "B4:q G4:e D5:q B4:e | C5:q A4:e F#4:q D5:e | G4:q. G4:q.",
     "G2:q. D3:q. | G2:q. D3:q. | G2:q. D3:q. | D3:q. D3:q. | G2:q. D3:q. | "
     "G2:q. D3:q. | G2:q. C3:q. | D3:q. D3:q. | G2:q. D3:q. | "
     "D3:q. D3:q. | G2:q. B2:q. | D3:q. D3:q. | G2:q. D3:q. | "
     "G2:q. B2:q. | D3:q. D3:q. | G2:q. G2:q."),

    ("20. Sonatina in C (Clementi, Op. 36 No. 1).mid", "Sonatina in C (Clementi, Op. 36 No. 1)", 112, (4, 4), C_MAJOR,
     "C5:h E5:q G4:q | C5:h r:q G4:q | C5:q D5:q E5:q F5:q | D5:h r:q G4:q | "
     "D5:h F5:q G4:q | D5:h r:q G4:q | D5:q E5:q F5:q D5:q | E5:h r:h | "
     "C5:q A4:q G4:q F4:q | E4:q G4:q C5:q E5:q | D5:q B4:q A4:q G4:q | F#4:q A4:q D5:q r:q | "
     "G4:q A4:q B4:q C5:q | D5:q E5:q F5:q D5:q | E5:q C5:q D5:q B4:q | C5:w",
     "C3:e G3:e E3:e G3:e C3:e G3:e E3:e G3:e | C3:e G3:e E3:e G3:e C3:q r:q | "
     "C3:e G3:e E3:e G3:e C3:e G3:e E3:e G3:e | G2:e G3:e D3:e G3:e G2:q r:q | "
     "G2:e G3:e F3:e G3:e G2:e G3:e F3:e G3:e | G2:e G3:e F3:e G3:e G2:q r:q | "
     "G2:e G3:e B2:e G3:e G2:e G3:e B2:e G3:e | C3:e G3:e E3:e G3:e C3:q r:q | "
     "F3:h D3:h | C3:h E3:h | G3:h D3:h | D3:h D3:q r:q | "
     "G3:h F3:h | E3:h D3:h | C3:h G2:h | C3:w"),

    ("21. Melody (Schumann, Op. 68 No. 1).mid", "Melody (Schumann, Op. 68 No. 1)", 92, (4, 4), C_MAJOR,
     "E5:q C5:q B4:q C5:q | D5:q B4:q A4:q B4:q | C5:q A4:q G4:q A4:q | B4:q G4:q F4:q G4:q | "
     "E5:q C5:q B4:q C5:q | D5:q B4:q A4:q B4:q | C5:q A4:q B4:q G4:q | C5:h. r:q | "
     "G4:q E5:q D5:q C5:q | B4:q A4:q G4:h | F4:q D5:q C5:q B4:q | A4:q G4:q F4:h | "
     "E5:q C5:q B4:q C5:q | D5:q B4:q A4:q B4:q | C5:q A4:q B4:q G4:q | C5:w",
     "C3:e G3:e E3:e G3:e C3:e G3:e E3:e G3:e | G2:e G3:e D3:e G3:e G2:e G3:e D3:e G3:e | "
     "A2:e E3:e C3:e E3:e E2:e E3:e B2:e E3:e | G2:e D3:e B2:e D3:e G2:e D3:e B2:e D3:e | "
     "C3:e G3:e E3:e G3:e C3:e G3:e E3:e G3:e | G2:e G3:e D3:e G3:e G2:e G3:e D3:e G3:e | "
     "F2:e C3:e A2:e C3:e G2:e D3:e B2:e D3:e | C3:h. r:q | "
     "C3:w | G2:w | D3:w | G2:w | "
     "C3:e G3:e E3:e G3:e C3:e G3:e E3:e G3:e | G2:e G3:e D3:e G3:e G2:e G3:e D3:e G3:e | "
     "F2:e C3:e A2:e C3:e G2:e D3:e B2:e D3:e | C3:w"),

    ("22. The Wild Rider (Schumann, Op. 68 No. 8).mid", "The Wild Rider (Schumann, Op. 68 No. 8)", 108, (6, 8), A_MINOR,
     "r:q. r:q E4:e | A4:q C5:e B4:q G#4:e | A4:q C5:e E5:q E5:e | F5:q D5:e B4:q G#4:e | A4:q. r:q E4:e | "
     "A4:q C5:e B4:q G#4:e | A4:q C5:e E5:q E5:e | D5:q B4:e G#4:q E4:e | A4:q. r:q C5:e | "
     "C5:q A4:e F4:q A4:e | C5:q A4:e F4:q A4:e | B4:q G4:e D4:q G4:e | C5:q. r:q E4:e | "
     "A4:q C5:e B4:q G#4:e | A4:q C5:e E5:q E5:e | D5:q B4:e G#4:q B4:e | A4:q. A4:q.",
     "r:q. r:q. | A2:q A3:e E3:q E3:e | A2:q A3:e C3:q C3:e | D3:q F3:e E3:q E3:e | A2:q. r:q. | "
     "A2:q A3:e E3:q E3:e | A2:q A3:e C3:q C3:e | E3:q E3:e E2:q E2:e | A2:q. r:q. | "
     "F2:q. F3:q. | F2:q. F3:q. | G2:q. G3:q. | C3:q. r:q. | "
     "A2:q A3:e E3:q E3:e | A2:q A3:e C3:q C3:e | E3:q E3:e E2:q E2:e | A2:q. A2:q."),

    ("23. Ecossaise in G (Beethoven).mid", "Ecossaise in G (Beethoven)", 116, (2, 4), G_MAJOR,
     "D5:e C5:e B4:e D5:e | G5:q B4:q | C5:e B4:e A4:e C5:e | F#5:q A4:q | "
     "D5:e C5:e B4:e D5:e | G5:q D5:q | C5:q A4:q | G4:q r:q | "
     "B4:e D5:e G5:e D5:e | C5:e A4:e F#4:e A4:e | B4:e D5:e G5:e D5:e | A4:q D5:q | "
     "D5:e C5:e B4:e D5:e | G5:q B4:q | C5:q A4:q | G4:h",
     "G3:q B3:q | G3:q D3:q | D3:q F#3:q | D3:q D3:q | "
     "G3:q B3:q | G3:q B3:q | C3:q D3:q | G2:q r:q | "
     "G3:q B3:q | D3:q A3:q | G3:q B3:q | D3:q D3:q | "
     "G3:q B3:q | G3:q D3:q | C3:q D3:q | G2:h"),

    ("24. March in D (C.P.E. Bach).mid", "March in D (C.P.E. Bach)", 108, (4, 4), D_MAJOR,
     "D5:q A4:q F#4:e G4:e A4:e F#4:e | D4:q A4:q D5:h | E5:q A4:q G4:e F#4:e E4:e G4:e | F#4:q D4:q D4:h | "
     "A4:q D5:q F#5:e E5:e D5:e F#5:e | E5:q A4:q A4:h | B4:q G4:q E4:q A4:q | D4:w | "
     "A4:q C#5:q E5:q A4:q | F#5:q D5:q A4:h | G5:q E5:q C#5:q A4:q | D5:q F#5:q A5:h | "
     "D5:q A4:q F#4:e G4:e A4:e F#4:e | G4:q B4:q E5:h | A4:q F#4:q E4:q C#4:q | D4:w",
     "D3:q F#3:q A3:q F#3:q | D3:q F#3:q A3:h | C#3:q A2:q C#3:q A2:q | D3:q A2:q D3:h | "
     "D3:q F#3:q A3:q D3:q | A2:q C#3:q E3:h | G2:q B2:q A2:q C#3:q | D3:w | "
     "A2:q C#3:q E3:q A2:q | D3:q F#3:q A3:h | A2:q C#3:q E3:q A2:q | D3:q F#3:q A3:h | "
     "D3:q F#3:q A3:q D3:q | G2:q B2:q E3:h | A2:q D3:q A2:q A2:q | D3:w"),

    # --- INTERMEDIATE (25-36) ---
    ("25. Prelude in C (Bach, BWV 846).mid", "Prelude in C (Bach, BWV 846)", 72, (4, 4), C_MAJOR,
     "G4:s C5:s E5:s G4:s C5:s E5:s G4:s C5:s E5:s G4:s C5:s E5:s G4:s C5:s E5:s G4:s | "
     "A4:s D5:s F5:s A4:s D5:s F5:s A4:s D5:s F5:s A4:s D5:s F5:s A4:s D5:s F5:s A4:s | "
     "G4:s D5:s F5:s G4:s D5:s F5:s G4:s D5:s F5:s G4:s D5:s F5:s G4:s D5:s F5:s G4:s | "
     "G4:s C5:s E5:s G4:s C5:s E5:s G4:s C5:s E5:s G4:s C5:s E5:s G4:s C5:s E5:s G4:s | "
     "A4:s E5:s A5:s A4:s E5:s A5:s A4:s E5:s A5:s A4:s E5:s A5:s A4:s E5:s A5:s A4:s | "
     "F#4:s A4:s D5:s F#4:s A4:s D5:s F#4:s A4:s D5:s F#4:s A4:s D5:s F#4:s A4:s D5:s F#4:s | "
     "G4:s D5:s G5:s G4:s D5:s G5:s G4:s D5:s G5:s G4:s D5:s G5:s G4:s D5:s G5:s G4:s | "
     "E4:s G4:s C5:s E4:s G4:s C5:s E4:s G4:s C5:s E4:s G4:s C5:s E4:s G4:s C5:s E4:s | "
     "E4:s G4:s C5:s E4:s G4:s C5:s E4:s G4:s C5:s E4:s G4:s C5:s E4:s G4:s C5:s E4:s | "
     "D4:s F#4:s C5:s D4:s F#4:s C5:s D4:s F#4:s C5:s D4:s F#4:s C5:s D4:s F#4:s C5:s D4:s | "
     "D4:s G4:s B4:s D4:s G4:s B4:s D4:s G4:s B4:s D4:s G4:s B4:s D4:s G4:s B4:s D4:s | "
     "E4:s G4:s C#5:s E4:s G4:s C#5:s E4:s G4:s C#5:s E4:s G4:s C#5:s E4:s G4:s C#5:s E4:s | "
     "D4:s A4:s D5:s D4:s A4:s D5:s D4:s A4:s D5:s D4:s A4:s D5:s D4:s A4:s D5:s D4:s | "
     "D4:s F4:s B4:s D4:s F4:s B4:s D4:s F4:s B4:s D4:s F4:s B4:s D4:s F4:s B4:s D4:s | "
     "C4:s G4:s C5:s C4:s G4:s C5:s C4:s G4:s C5:s C4:s G4:s C5:s C4:s G4:s C5:s C4:s | "
     "C4+E4+G4+C5:w",
     "C3:h E3:h | C3:h D3:h | B2:h D3:h | C3:h E3:h | "
     "C3:h E3:h | C3:h D3:h | B2:h D3:h | B2:h C3:h | "
     "A2:h E3:h | D2:h A2:h | G2:h D3:h | G2:h Bb2:h | "
     "F2:h A2:h | G2:h B2:h | C3:h E3:h | C3:w"),

    ("26. F\u00fcr Elise (Beethoven).mid", "F\u00fcr Elise (Beethoven)", 60, (3, 8), A_MINOR,
     "r:q E5:s D#5:s | E5:s D#5:s E5:s B4:s D5:s C5:s | A4:e r:s C4:s E4:s A4:s | B4:e r:s E4:s G#4:s B4:s | "
     "C5:e r:s E4:s E5:s D#5:s | E5:s D#5:s E5:s B4:s D5:s C5:s | A4:e r:s C4:s E4:s A4:s | "
     "B4:e r:s E4:s C5:s B4:s | A4:e r:s B4:s C5:s D5:s | E5:e. G4:s F5:s E5:s | D5:e. F4:s E5:s D5:s | "
     "C5:e. E4:s D5:s C5:s | B4:e r:s E4:s E5:s r:s | r:s E5:s E6:s D#6:s E5:s D#5:s | "
     "E5:s D#5:s E5:s B4:s D5:s C5:s | A4:q.",
     "r:q. | r:q. | A2:s E3:s A3:s r:e. | E2:s E3:s G#3:s r:e. | "
     "A2:s E3:s A3:s r:e. | r:q. | A2:s E3:s A3:s r:e. | "
     "E2:s E3:s G#3:s r:e. | A2:s E3:s A3:s r:e. | C3:s G3:s B3:s r:e. | G2:s G3:s B3:s r:e. | "
     "A2:s E3:s A3:s r:e. | E2:s E3:s E3:s r:e. | E3:q. | "
     "r:q. | A2:q."),

    ("27. Sonata in C (Mozart, K. 545).mid", "Sonata in C (Mozart, K. 545)", 112, (4, 4), C_MAJOR,
     "C5:h E5:q G5:q | B4:q. C5:s D5:s C5:q r:q | A5:h G5:q C6:q | G5:q. F5:s G5:s E5:q r:q | "
     "A4:e B4:e C5:e D5:e E5:e F5:e G5:e A5:e | G5:e F5:e E5:e D5:e C5:e B4:e A4:e G4:e | "
     "F4:e G4:e A4:e B4:e C5:e D5:e E5:e F5:e | E5:e D5:e C5:e B4:e A4:e G4:e F4:e E4:e | "
     "D4:e E4:e F4:e G4:e A4:e B4:e C5:e D5:e | C5:e B4:e A4:e G4:e F4:e E4:e D4:e C4:e | "
     "D4:q G4:q B4:q D5:q | C5:h r:h | "
     "G5:q E5:q C5:q G4:q | A4:q F5:q D5:q B4:q | C5:q E5:q D5:q B4:q | C5:w",
     "C3:e G3:e E3:e G3:e C3:e G3:e E3:e G3:e | D3:e G3:e F3:e G3:e C3:e G3:e E3:e G3:e | "
     "F3:e A3:e B3:e A3:e E3:e G3:e B3:e G3:e | G2:e D3:e B2:e D3:e C3:e G3:e E3:e G3:e | "
     "F3:q A3:q B3:h | E3:q G3:q B3:h | "
     "D3:q F3:q B3:h | C3:q E3:q G3:h | "
     "G2:q B2:q D3:h | C3:q E3:q G3:h | "
     "G2:h G2:h | C3:h r:h | "
     "C3:e G3:e E3:e G3:e C3:e G3:e E3:e G3:e | F2:e C3:e G2:e D3:e G2:e D3:e B2:e D3:e | "
     "C3:h G2:h | C3:w"),

    ("28. The Happy Farmer (Schumann, Op. 68 No. 10).mid", "The Happy Farmer (Schumann, Op. 68 No. 10)", 104, (4, 4), F_MAJOR,
     "r:h. C5:q | F5:q. A4:e Bb4:q G4:q | A4:q C5:q F5:q A5:q | G5:q. E5:e C5:q Bb4:q | A4:q F4:q r:q C5:q | "
     "F5:q. A4:e Bb4:q G4:q | A4:q C5:q F5:q A5:q | G5:q E5:q C5:q E5:q | F5:h. r:q | "
     "Bb5:q. G5:e E5:q C5:q | A5:q. F5:e C5:q A4:q | G5:q. E5:e C5:q Bb4:q | A4:q F4:q r:q C5:q | "
     "F5:q. A4:e Bb4:q G4:q | A4:q C5:q F5:q A5:q | G5:q E5:q C5:q E5:q | F5:w",
     "r:h. C3:q | F2:q A2+C3:q G2:q Bb2+C3:q | F2:q A2+C3:q F2:q A2+C3:q | C3:q E3+G3:q C3:q E3+G3:q | F2:q A2+C3:q F2:q C3:q | "
     "F2:q A2+C3:q G2:q Bb2+C3:q | F2:q A2+C3:q F2:q A2+C3:q | C3:q G3:q C3:q Bb2:q | A2:h. r:q | "
     "C3:q Bb3:q C3:q Bb3:q | F2:q A3:q F2:q A3:q | C3:q G3:q C3:q E3:q | F2:q A2+C3:q F2:q C3:q | "
     "F2:q A2+C3:q G2:q Bb2+C3:q | F2:q A2+C3:q F2:q A2+C3:q | C3:q G3:q C3:q Bb2:q | F2:w"),

    ("29. Prelude in E minor (Chopin, Op. 28 No. 4).mid", "Prelude in E minor (Chopin, Op. 28 No. 4)", 62, (4, 4), E_MINOR,
     "r:h. B4:q | G5:h. F#5:q | F#5:h. F#5:q | E5:h. D#5:q | "
     "D5:h. D5:q | C5:h. B4:q | B4:h. A4:q | A4:h. G#4:q | "
     "G4:h. F#4:q | F#4:h. F#4:q | B4:h. A4:q | E4:w",
     "r:w | E3+G3+B3:e E3+G3+B3:e E3+G3+B3:e E3+G3+B3:e E3+G3+B3:e E3+G3+B3:e E3+G3+B3:e E3+G3+B3:e | "
     "D#3+F#3+B3:e D#3+F#3+B3:e D#3+F#3+B3:e D#3+F#3+B3:e D3+F#3+A3:e D3+F#3+A3:e D3+F#3+A3:e D3+F#3+A3:e | "
     "C3+E3+A3:e C3+E3+A3:e C3+E3+A3:e C3+E3+A3:e B2+E3+G3:e B2+E3+G3:e B2+E3+G3:e B2+E3+G3:e | "
     "Bb2+D3+G3:e Bb2+D3+G3:e Bb2+D3+G3:e Bb2+D3+G3:e A2+D3+F#3:e A2+D3+F#3:e A2+D3+F#3:e A2+D3+F#3:e | "
     "A2+C3+E3:e A2+C3+E3:e A2+C3+E3:e A2+C3+E3:e G#2+B2+E3:e G#2+B2+E3:e G#2+B2+E3:e G#2+B2+E3:e | "
     "G2+B2+E3:e G2+B2+E3:e G2+B2+E3:e G2+B2+E3:e F#2+A2+D#3:e F#2+A2+D#3:e F#2+A2+D#3:e F#2+A2+D#3:e | "
     "F2+A2+D3:e F2+A2+D3:e F2+A2+D3:e F2+A2+D3:e E2+G#2+D3:e E2+G#2+D3:e E2+G#2+D3:e E2+G#2+D3:e | "
     "E2+G2+C#3:e E2+G2+C#3:e E2+G2+C#3:e E2+G2+C#3:e D#2+F#2+B2:e D#2+F#2+B2:e D#2+F#2+B2:e D#2+F#2+B2:e | "
     "B2+E3+G3:e B2+E3+G3:e B2+E3+G3:e B2+E3+G3:e B2+D#3+F#3:e B2+D#3+F#3:e B2+D#3+F#3:e B2+D#3+F#3:e | "
     "B2+E3+G3:q B2+D#3+F#3:q B2+D#3+F#3:h | E2+B2:w"),

    ("30. Prelude in A major (Chopin, Op. 28 No. 7).mid", "Prelude in A major (Chopin, Op. 28 No. 7)", 76, (3, 4), A_MAJOR,
     "r:h E4:q | C#5:q. D5:e B4:q | B4:h C#5:q | D5:q. E5:e C#5:q | C#5:h E4:q | "
     "F#5:q. G#5:e E5:q | E5:h A4:q | D5:q. C#5:e B4:q | B4:h E4:q | "
     "C#5:q. D5:e B4:q | B4:h C#5:q | F#5:q. G#5:e E5:q | E5:h C#5:q | "
     "D5:q. E5:e C#5:q | B4:q. C#5:e A4:q | A4:h.",
     "r:h. | A2:q E3+A3:q E3+A3:q | E2:q E3+G#3:q E3+G#3:q | E2:q E3+G#3:q E3+G#3:q | A2:q E3+A3:q E3+A3:q | "
     "D3:q F#3+A3:q F#3+A3:q | A2:q E3+A3:q E3+A3:q | E2:q E3+G#3:q E3+G#3:q | E2:q E3+G#3:q E3+G#3:q | "
     "A2:q E3+A3:q E3+A3:q | E2:q E3+G#3:q E3+G#3:q | F#2:q C#3+A3:q C#3+A3:q | C#3:q E#3+G#3:q E#3+G#3:q | "
     "D3:q F#3+A3:q F#3+A3:q | E2:q E3+G#3:q E3+G#3:q | A2+E3:h."),

    ("31. Invention No. 1 in C (Bach, BWV 772).mid", "Invention No. 1 in C (Bach, BWV 772)", 84, (4, 4), C_MAJOR,
     "r:s C4:s D4:s E4:s F4:s D4:s E4:s C4:s G4:e C5:e B4:e C5:e | "
     "D5:s G4:s A4:s B4:s C5:s A4:s B4:s G4:s D5:e G5:e F5:e G5:e | "
     "E5:s A5:s G5:s F5:s E5:s G5:s F5:s A5:s G5:s F5:s E5:s D5:s C5:s E5:s D5:s F#5:s | "
     "G5:e B4:e D5:e G4:e G4:q r:q | "
     "r:s G4:s A4:s B4:s C5:s A4:s B4:s G4:s F#5:e A4:e D5:e C5:e | "
     "B4:s G4:s A4:s B4:s C5:s A4:s B4:s G4:s D5:e B4:e G4:e B4:e | "
     "C5:s E5:s D5:s C5:s B4:s D5:s C5:s E5:s D5:s C5:s B4:s A4:s G4:s B4:s A4:s C5:s | "
     "B4:e G4:e E5:e C5:e A4:e F#4:e D5:e B4:e | "
     "G4:s B4:s A4:s C5:s B4:s D5:s C5:s E5:s D5:e B4:e G4:q | "
     "r:s E5:s D5:s C5:s B4:s D5:s C5:s E5:s D5:s C5:s B4:s A4:s G4:s B4:s A4:s C5:s | "
     "F4:s A4:s G4:s B4:s A4:s C5:s B4:s D5:s C5:e A4:e F4:q | "
     "r:s D5:s C5:s B4:s A4:s C5:s B4:s D5:s C5:e E5:e D5:e F5:e | "
     "E5:e C5:e D5:e B4:e C5:e G4:e E4:e G4:e | C5:w",
     "r:h r:s C2:s D2:s E2:s F2:s D2:s E2:s C2:s | "
     "G2:e B1:e D2:e G2:e r:s G2:s A2:s B2:s C3:s A2:s B2:s G2:s | "
     "C3:e E2:e G2:e C3:e D2:e F#2:e A2:e D3:e | "
     "G2:s B2:s A2:s C3:s B2:s D3:s C3:s E3:s D3:e B2:e G2:q | "
     "E2:e G2:e C3:e E2:e D2:e F#2:e A2:e D2:e | "
     "G2:e B1:e D2:e G2:e F#2:e G2:e B1:e G2:e | "
     "A1:e C2:e E2:e A2:e D2:e F#2:e A2:e D2:e | "
     "G1:s B1:s A1:s C2:s B1:s D2:s C2:s E2:s D2:s F#2:s E2:s G2:s F#2:s A2:s G2:s B2:s | "
     "E2:e G2:e C3:e E2:e G2:e D2:e B1:e G1:e | "
     "C2:e E2:e A2:e C2:e F2:e A2:e D2:e F2:e | "
     "B1:e D2:e G2:e B1:e E2:e G2:e C2:e E2:e | "
     "A1:e C2:e F2:e A1:e G1:e B1:e D2:e G1:e | "
     "C2:e E2:e G1:e B1:e C2:h | C2+C3:w"),

    ("32. Invention No. 4 in D minor (Bach, BWV 775).mid", "Invention No. 4 in D minor (Bach, BWV 775)", 72, (3, 8), D_MINOR,
     "D4:s E4:s F4:s G4:s A4:s Bb4:s | C#4:s Bb4:s A4:s G4:s F4:s E4:s | F4:e A4:e D5:e | G4:e C#5:e E5:e | "
     "D5:s E5:s F5:s G5:s A5:s F5:s | E5:s D5:s C5:s B4:s A4:s G4:s | A4:e C5:e F5:e | Bb4:e E5:e G5:e | "
     "F5:s E5:s D5:s C5:s Bb4:s A4:s | G4:s F4:s E4:s D4:s C#4:s E4:s | D4:e F4:e A4:e | Bb4:e G4:e E4:e | "
     "A4:s G4:s F4:s E4:s D4:s C#4:s | D4:e F4:e A4:e | E4:e G4:e C#5:e | D5:q.",
     "r:q. | r:q. | D3:s E3:s F3:s G3:s A3:s Bb3:s | C#3:s Bb3:s A3:s G3:s F3:s E3:s | "
     "F3:e A3:e D3:e | A2:e C3:e E3:e | F3:s G3:s A3:s Bb3:s C4:s A3:s | G3:s F3:s E3:s D3:s C3:s Bb2:s | "
     "A2:e C3:e F3:e | Bb2:e G2:e A2:e | D3:s E3:s F3:s G3:s A3:s F3:s | G3:s A3:s Bb3:s G3:s A3:s E3:s | "
     "F3:e D3:e A2:e | D3:e F3:e A3:e | A2:e E3:e A3:e | D3:q."),

    ("33. Arietta (Grieg, Op. 12 No. 1).mid", "Arietta (Grieg, Op. 12 No. 1)", 72, (4, 4), EB_MAJOR,
     "G5:h Eb5:q. F5:e | G5:h Bb4:h | C5:q. D5:e Eb5:q C5:q | D5:h Bb4:h | "
     "Eb5:h C5:q. D5:e | Eb5:h G4:h | Ab4:q. Bb4:e C5:q Ab4:q | Bb4:w | "
     "G5:h Eb5:q. F5:e | G5:h Bb5:h | Ab5:q. G5:e F5:q Eb5:q | D5:h Bb4:h | "
     "C5:q. D5:e Eb5:q F5:q | G5:h Bb4:h | Ab4:q. G4:e F4:q Bb4:q | Eb4:w",
     "Eb2:e Bb2:e G3:e Bb2:e Eb2:e Bb2:e G3:e Bb2:e | Eb2:e Bb2:e G3:e Bb2:e Eb2:e Bb2:e G3:e Bb2:e | "
     "Ab2:e Eb3:e C4:e Eb3:e Ab2:e Eb3:e C4:e Eb3:e | Bb2:e F3:e Bb3:e F3:e Bb2:e F3:e Bb3:e F3:e | "
     "C3:e G3:e C4:e G3:e C3:e G3:e C4:e G3:e | G2:e D3:e Bb3:e D3:e G2:e D3:e Bb3:e D3:e | "
     "F2:e C3:e Ab3:e C3:e F2:e C3:e Ab3:e C3:e | Bb2:e F3:e Bb3:e F3:e Bb2:e F3:e Bb3:e F3:e | "
     "Eb2:e Bb2:e G3:e Bb2:e Eb2:e Bb2:e G3:e Bb2:e | Eb2:e Bb2:e G3:e Bb2:e Eb2:e Bb2:e G3:e Bb2:e | "
     "F2:e C3:e Ab3:e C3:e F2:e C3:e Ab3:e C3:e | Bb2:e F3:e Bb3:e F3:e Bb2:e F3:e Bb3:e F3:e | "
     "Ab2:e Eb3:e C4:e Eb3:e Ab2:e Eb3:e C4:e Eb3:e | Eb2:e Bb2:e G3:e Bb2:e G2:e D3:e Bb3:e D3:e | "
     "F2:e C3:e Ab3:e C3:e Bb2:e F3:e Bb3:e F3:e | Eb2+Eb3:w"),

    ("34. To a Wild Rose (MacDowell, Op. 51 No. 1).mid", "To a Wild Rose (MacDowell, Op. 51 No. 1)", 76, (4, 4), A_MAJOR,
     "r:h E4:q F#4:q | A4:h. E4:q | F#4:h. E4:q | A4:h. B4:q | C#5:h. E4:q | "
     "F#5:h. E5:q | D5:h C#5:h | B4:w | r:h E4:q F#4:q | "
     "A4:h. E4:q | F#4:h. E4:q | A4:h. B4:q | C#5:h. E5:q | "
     "D5:h B4:q A4:q | F#4:h G#4:h | A4:w",
     "r:w | A2+E3:h C#3+E3:h | D3+F#3:h A2+E3:h | A2+E3:h E3+G#3:h | A2+E3:h C#3+E3:h | "
     "D3+F#3:h A2+E3:h | B2+F#3:h E3+G#3:h | E2+B2+E3:w | r:w | "
     "A2+E3:h C#3+E3:h | D3+F#3:h A2+E3:h | A2+E3:h E3+G#3:h | A2+E3:h C#3+E3:h | "
     "D3+F#3:h E3+G#3:h | D3+F#3:h E2+E3:h | A2+E3:w"),

    ("35. Morning Prayer (Tchaikovsky, Op. 39 No. 1).mid", "Morning Prayer (Tchaikovsky, Op. 39 No. 1)", 76, (3, 4), G_MAJOR,
     "B4:h C5:q | D5:h B4:q | A4:h B4:q | C5:h. | B4:h C5:q | D5:h E5:q | D5:h C5:q | B4:h. | "
     "D5:h E5:q | F#5:h D5:q | E5:h C5:q | D5:h. | B4:h C5:q | A4:h B4:q | G4:h F#4:q | G4:h.",
     "G3:h A3:q | B3:h G3:q | D3:h G3:q | D3:h. | G3:h A3:q | B3:h C4:q | B3:h A3:q | G3:h. | "
     "B3:h C4:q | D4:h B3:q | C4:h A3:q | B3:h. | G3:h E3:q | D3:h D3:q | D3:h D3:q | G2+G3:h."),

    ("36. Gymnop\u00e9die No. 1 (Satie).mid", "Gymnop\u00e9die No. 1 (Satie)", 76, (3, 4), D_MAJOR,
     "r:h. | r:h. | r:h. | r:h. | "
     "r:q F#5:q A5:q | G5:q F#5:q C#5:q | B4:q C#5:q D5:q | A4:h. | "
     "F#4:h. | F#4:h. | F#4:h. | F#4:h. | "
     "r:q F#5:q A5:q | G5:q F#5:q C#5:q | B4:q C#5:q D5:q | A4:h.",
     "G2:q B2+D3+F#3:h | D2:q A2+C#3+F#3:h | G2:q B2+D3+F#3:h | D2:q A2+C#3+F#3:h | "
     "G2:q B2+D3+F#3:h | D2:q A2+C#3+F#3:h | G2:q B2+D3+F#3:h | D2:q A2+C#3+F#3:h | "
     "E2:q G2+B2+D3:h | A2:q A2+C#3+E3:h | D2:q A2+D3+F#3:h | D2:q A2+D3+F#3:h | "
     "G2:q B2+D3+F#3:h | D2:q A2+C#3+F#3:h | G2:q B2+D3+F#3:h | D2:q A2+C#3+F#3:h"),

    # --- ADVANCED (37-48) ---
    ("37. Moonlight Sonata (Beethoven, Op. 27 No. 2, I).mid", "Moonlight Sonata (Beethoven, Op. 27 No. 2, I)", 56, (4, 4), CS_MINOR,
     "G#4:e C#5:e E5:e G#4:e C#5:e E5:e G#4:e C#5:e | G#4:e C#5:e E5:e G#4:e C#5:e E5:e G#4:e C#5:e | "
     "A4:e C#5:e E5:e A4:e C#5:e E5:e A4:e D5:e | G#4:e C#5:e F#5:e G#4:e C#5:e E5:e G#4:e B#4:e | "
     "G#4:e C#5:e E5:e G#4:e C#5:e E5:e G#5:q | G#5:h. G#5:q | "
     "A5:h. A5:q | G#5:h F#5:h | "
     "E5:e G#4:e C#5:e E5:e G#4:e C#5:e G#5:q | G#5:h. G#5:q | "
     "A5:h B5:h | C#6:w",
     "C#2+C#3:w | B1+B2:w | A1+A2:h F#2:h | G#1+G#2:h G#2:h | "
     "C#2+C#3:w | B1+B2:w | A1+A2:w | G#1+G#2:w | "
     "C#2+C#3:w | B1+B2:w | F#2+F#3:h G#2+G#3:h | C#2+C#3:w"),

    ("38. Path\u00e9tique Sonata (Beethoven, Op. 13, II).mid", "Path\u00e9tique Sonata (Beethoven, Op. 13, II)", 56, (2, 4), AB_MAJOR,
     "C5:h | Bb4:h | Eb5:q. D5:e | Db5:q C5:q | "
     "F5:q. Eb5:e | Ab4:q Bb4:q | C5:q. Db5:e | Bb4:h | "
     "C5:h | Bb4:h | Eb5:q. F5:e | G5:q Ab5:q | "
     "F5:q. Eb5:e | Db5:q C5:q | Bb4:q G4:q | Ab4:h",
     "Ab2:s Eb3:s Ab3:s Eb3:s Ab2:s Eb3:s Ab3:s Eb3:s | G2:s Eb3:s Bb3:s Eb3:s G2:s Eb3:s Bb3:s Eb3:s | "
     "G2:s Eb3:s Bb3:s Eb3:s G2:s Eb3:s Bb3:s Eb3:s | Ab2:s Eb3:s Ab3:s Eb3:s Ab2:s Eb3:s Ab3:s Eb3:s | "
     "Db3:s F3:s Ab3:s F3:s C3:s Eb3:s Ab3:s Eb3:s | F2:s C3:s F3:s C3:s Bb2:s D3:s F3:s D3:s | "
     "Eb3:s Ab3:s C4:s Ab3:s Eb3:s G3:s Bb3:s G3:s | Eb2:s Bb2:s Eb3:s Bb2:s Eb2:q | "
     "Ab2:s Eb3:s Ab3:s Eb3:s Ab2:s Eb3:s Ab3:s Eb3:s | G2:s Eb3:s Bb3:s Eb3:s G2:s Eb3:s Bb3:s Eb3:s | "
     "C3:s G3:s C4:s G3:s F2:s C3:s Ab3:s C3:s | Eb2:s Bb2:s Eb3:s Bb2:s Ab2:s Eb3:s C4:s Eb3:s | "
     "Db3:s F3:s Ab3:s F3:s C3:s Eb3:s Ab3:s Eb3:s | Bb2:s F3:s Ab3:s F3:s Eb3:s Ab3:s C4:s Ab3:s | "
     "Eb2:s Bb2:s Eb3:s Bb2:s Eb2:s Bb2:s Db3:s Bb2:s | Ab2+Eb3+Ab3:h"),

    ("39. Nocturne in Eb (Chopin, Op. 9 No. 2).mid", "Nocturne in Eb (Chopin, Op. 9 No. 2)", 54, (12, 8), EB_MAJOR,
     "r:w r:q. Bb4:e | G5:h. F5:e G5:e F5:e Eb5:q. | D5:q. Eb5:q. C5:q. Bb4:q G4:e | "
     "Bb4:h. Ab4:e Bb4:e Ab4:e G4:q. | F4:q. G4:q. Eb4:q. r:q Bb4:e | "
     "G5:h. F5:e G5:e F5:e Eb5:q. | D5:q. Eb5:q. C5:q. Bb4:q D5:e | "
     "C5:q. D5:q. Eb5:q. F5:q. | G5:q. F5:q. Eb5:q. r:q Bb4:e | "
     "C6:q. Bb5:q. Ab5:q. G5:q. | F5:q. Eb5:q. D5:q. C5:q. | Bb4:q. G4:q. Eb5:h.",
     "r:w r:h | Eb2:e Bb2+G3:e Eb3+Bb3:e Eb2:e Bb2+G3:e Eb3+Bb3:e Bb1:e F2+D3:e Bb2+F3:e Eb2:e Bb2+G3:e Eb3+Bb3:e | "
     "Ab2:e Eb3+C4:e Ab3:e Ab2:e Eb3+C4:e Ab3:e Eb2:e Bb2+G3:e Eb3:e Eb2:e Bb2+G3:e Eb3:e | "
     "F2:e C3+Ab3:e F3:e Bb1:e F2+D3:e Bb2:e Eb2:e Bb2+G3:e Eb3:e Eb2:e Bb2+G3:e Eb3:e | "
     "Bb1:e F2+D3:e Bb2:e Bb1:e F2+D3:e Bb2:e Eb2:e Bb2+G3:e Eb3:e Eb2:e Bb2+G3:e Eb3:e | "
     "Eb2:e Bb2+G3:e Eb3+Bb3:e Eb2:e Bb2+G3:e Eb3+Bb3:e Bb1:e F2+D3:e Bb2+F3:e Eb2:e Bb2+G3:e Eb3+Bb3:e | "
     "Ab2:e Eb3+C4:e Ab3:e Ab2:e Eb3+C4:e Ab3:e Eb2:e Bb2+G3:e Eb3:e G2:e D3+B3:e G3:e | "
     "C3:e G3+D4:e C4:e Bb2:e F3+D4:e Bb3:e Ab2:e Eb3+C4:e Ab3:e Bb2:e F3+D4:e Bb3:e | "
     "Eb2:e Bb2+G3:e Eb3:e Bb2:e F3+D4:e Bb3:e Eb2:e Bb2+G3:e Eb3:e Eb2:e Bb2+G3:e Eb3:e | "
     "Ab2:e Eb3+C4:e Ab3:e G2:e Eb3+Bb3:e G3:e F2:e C3+Ab3:e F3:e Eb2:e Bb2+G3:e Eb3:e | "
     "Bb2:e F3+D4:e Bb3:e C3:e G3+D4:e C4:e Ab2:e Eb3+C4:e Ab3:e Bb2:e F3+D4:e Bb3:e | "
     "Eb2:q. Eb3:q. Eb2+Bb2+Eb3:h."),

    ("40. Waltz in C# minor (Chopin, Op. 64 No. 2).mid", "Waltz in C# minor (Chopin, Op. 64 No. 2)", 120, (3, 4), CS_MINOR,
     "r:h G#4:q | E5:h D#5:q | C#5:h B#4:q | C#5:h E5:q | A5:h G#5:q | "
     "F#5:h E5:q | D#5:h C#5:q | B#4:h C#5:q | G#4:h G#4:q | "
     "E5:h D#5:q | C#5:h B#4:q | C#5:h E5:q | A5:h G#5:q | "
     "F#5:q E5:q D#5:q | E5:q D#5:q C#5:q | B#4:q D#5:q G#5:q | C#5:h.",
     "r:h. | C#3:q G#3+C#4:q G#3+C#4:q | C#3:q G#3+C#4:q G#3+C#4:q | A2:q E3+A3:q E3+A3:q | F#2:q C#3+A3:q C#3+A3:q | "
     "D#3:q A3+C#4:q A3+C#4:q | G#2:q F#3+B#3:q F#3+B#3:q | G#2:q F#3+B#3:q F#3+B#3:q | C#3:q G#3+C#4:q G#3+C#4:q | "
     "C#3:q G#3+C#4:q G#3+C#4:q | C#3:q G#3+C#4:q G#3+C#4:q | A2:q E3+A3:q E3+A3:q | F#2:q C#3+A3:q C#3+A3:q | "
     "B2:q F#3+A3:q F#3+A3:q | C#3:q G#3+C#4:q G#3+C#4:q | G#2:q F#3+B#3:q F#3+B#3:q | C#3+G#3:h."),

    ("41. Prelude in C minor (Bach, BWV 847).mid", "Prelude in C minor (Bach, BWV 847)", 92, (4, 4), C_MINOR,
     "C5:s Eb4:s D4:s Eb4:s C5:s Eb4:s D4:s Eb4:s C5:s Eb4:s D4:s Eb4:s C5:s Eb4:s D4:s Eb4:s | "
     "Ab4:s F4:s E4:s F4:s Ab4:s F4:s E4:s F4:s Ab4:s F4:s E4:s F4:s Ab4:s F4:s E4:s F4:s | "
     "B4:s F4:s Eb4:s F4:s B4:s F4:s Eb4:s F4:s B4:s F4:s Eb4:s F4:s B4:s F4:s Eb4:s F4:s | "
     "C5:s G4:s F4:s G4:s C5:s G4:s F4:s G4:s C5:s G4:s F4:s G4:s C5:s G4:s F4:s G4:s | "
     "Eb5:s Ab4:s G4:s Ab4:s Eb5:s Ab4:s G4:s Ab4:s Eb5:s Ab4:s G4:s Ab4:s Eb5:s Ab4:s G4:s Ab4:s | "
     "D5:s F#4:s E4:s F#4:s D5:s F#4:s E4:s F#4:s D5:s F#4:s E4:s F#4:s D5:s F#4:s E4:s F#4:s | "
     "D5:s G4:s F#4:s G4:s D5:s G4:s F#4:s G4:s D5:s G4:s F#4:s G4:s D5:s G4:s F#4:s G4:s | "
     "C5:s E4:s D4:s E4:s C5:s E4:s D4:s E4:s C5:s E4:s D4:s E4:s C5:s E4:s D4:s E4:s | "
     "C5:s F4:s E4:s F4:s C5:s F4:s E4:s F4:s C5:s F4:s E4:s F4:s C5:s F4:s E4:s F4:s | "
     "B4:s D4:s C4:s D4:s B4:s D4:s C4:s D4:s B4:s D4:s C4:s D4:s B4:s D4:s C4:s D4:s | "
     "C5:s Eb4:s G4:s Eb4:s C5:s Eb4:s G4:s Eb4:s B4:s D4:s G4:s D4:s B4:s D4:s G4:s D4:s | "
     "C5+E5+G5:w",
     "C3:s G3:s F3:s G3:s C3:s G3:s F3:s G3:s C3:s G3:s F3:s G3:s C3:s G3:s F3:s G3:s | "
     "C3:s Ab3:s G3:s Ab3:s C3:s Ab3:s G3:s Ab3:s C3:s Ab3:s G3:s Ab3:s C3:s Ab3:s G3:s Ab3:s | "
     "C3:s Ab3:s G3:s Ab3:s C3:s Ab3:s G3:s Ab3:s C3:s Ab3:s G3:s Ab3:s C3:s Ab3:s G3:s Ab3:s | "
     "C3:s Eb3:s D3:s Eb3:s C3:s Eb3:s D3:s Eb3:s C3:s Eb3:s D3:s Eb3:s C3:s Eb3:s D3:s Eb3:s | "
     "C3:s Bb3:s A3:s Bb3:s C3:s Bb3:s A3:s Bb3:s C3:s Bb3:s A3:s Bb3:s C3:s Bb3:s A3:s Bb3:s | "
     "C3:s A3:s G3:s A3:s C3:s A3:s G3:s A3:s C3:s A3:s G3:s A3:s C3:s A3:s G3:s A3:s | "
     "Bb2:s Bb3:s A3:s Bb3:s Bb2:s Bb3:s A3:s Bb3:s Bb2:s Bb3:s A3:s Bb3:s Bb2:s Bb3:s A3:s Bb3:s | "
     "Bb2:s G3:s F3:s G3:s Bb2:s G3:s F3:s G3:s Bb2:s G3:s F3:s G3:s Bb2:s G3:s F3:s G3:s | "
     "Ab2:s Ab3:s G3:s Ab3:s Ab2:s Ab3:s G3:s Ab3:s Ab2:s Ab3:s G3:s Ab3:s Ab2:s Ab3:s G3:s Ab3:s | "
     "G2:s F3:s Eb3:s F3:s G2:s F3:s Eb3:s F3:s G2:s F3:s Eb3:s F3:s G2:s F3:s Eb3:s F3:s | "
     "C3:h G2:h | C2+C3:w"),

    ("42. Solfeggietto (C.P.E. Bach, H. 220).mid", "Solfeggietto (C.P.E. Bach, H. 220)", 116, (4, 4), C_MINOR,
     "r:s C4:s Eb4:s C4:s G4:s Eb4:s C5:s G4:s Eb5:s C5:s D5:s B4:s G4:s F4:s D4:s B3:s | "
     "C4:s Eb4:s G4:s C5:s Eb5:s C5:s G4:s Eb4:s D4:s F4:s B4:s D5:s G4:s F4:s D4:s B3:s | "
     "C4:s Eb4:s G4:s C5:s Eb5:s C5:s Bb4:s Ab4:s G4:s Bb4:s Eb5:s G5:s Bb4:s Ab4:s G4:s F4:s | "
     "Eb4:s G4:s Bb4:s Eb5:s G5:s Eb5:s Bb4:s G4:s F4:s Ab4:s D5:s F5:s Bb4:s Ab4:s F4:s D4:s | "
     "Eb4:s G4:s Bb4:s Eb5:s G4:s Bb4:s Eb5:s G4:s Ab4:s C5:s F5:s Ab4:s F4:s Ab4:s D5:s F4:s | "
     "G4:s Bb4:s Eb5:s G4:s Eb4:s G4:s C5:s Eb4:s F4:s A4:s D5:s F4:s D4:s F4:s B4:s D4:s | "
     "C5:s G4:s Eb4:s C4:s C5:s Ab4:s F4:s C4:s B4:s G4:s D4:s B3:s C5:s G4:s Eb4:s C4:s | "
     "Ab4:s F4:s D4:s B3:s G4:s F4:s D4:s B3:s C4:s Eb4:s G4:s C5:s Eb5:s C5:s G4:s Eb4:s | "
     "F4:s Ab4:s C5:s F5:s Ab5:s F5:s C5:s Ab4:s G4:s B4:s D5:s G5:s F5:s D5:s B4:s G4:s | "
     "C5:s Eb5:s G5:s C6:s G5:s Eb5:s C5:s G4:s Ab4:s F5:s D5:s B4:s G4:s F4:s D4:s B3:s | "
     "C4:s Eb4:s G4:s C5:s Eb5:s D5:s C5:s B4:s C5:s G4:s Eb4:s C4:s G4:s B4:s D5:s G4:s | "
     "C5:w",
     "C3:q r:q G2:q r:q | C3:q r:q G2:q r:q | C3:q r:q Eb3:q r:q | Eb3:q r:q Bb2:q r:q | "
     "Eb3:h F2:h | Eb2:h D2:h | C2:q F2:q G2:q C3:q | F2:q G2:q C3:h | "
     "F2:h G2:h | C3:q Eb3:q G2:h | C3:h G2:h | C2+C3:w"),

    ("43. Turkish March (Mozart, K. 331, III).mid", "Turkish March (Mozart, K. 331, III)", 120, (2, 4), A_MINOR,
     "r:q. B4:s A4:s | G#4:s A4:s C5:q D5:s C5:s | B4:s C5:s E5:q F5:s E5:s | "
     "D#5:s E5:s B5:s A5:s G#5:s A5:s B5:s A5:s | G#5:s A5:s C6:q A5:e | "
     "C6:e G5:s A5:s B5:e A5:e | G5:e A5:e G5:s F#5:s E5:e | "
     "E5:e G5:s F#5:s E5:e D5:e | E5:h | "
     "r:q. B4:s A4:s | G#4:s A4:s C5:q D5:s C5:s | B4:s C5:s E5:q F5:s E5:s | "
     "D#5:s E5:s B5:s A5:s G#5:s A5:s B5:s A5:s | G#5:s A5:s C6:q A5:e | "
     "G#5:e A5:e B5:e E5:e | C6:e B5:e A5:e G#5:e | A5:h",
     "r:h | A2:e C3+E3:e A2:e C3+E3:e | A2:e D3+F3:e A2:e C3+E3:e | "
     "A2:e D3+F3:e A2:e C3+E3:e | A2:e C3+E3:e A2:e C3+E3:e | "
     "E3:e G3+B3:e E3:e G3+B3:e | E3:e G3+B3:e B2:e F#3+A3:e | "
     "E3:e G3+B3:e B2:e F#3+A3:e | E3:h | "
     "r:h | A2:e C3+E3:e A2:e C3+E3:e | A2:e D3+F3:e A2:e C3+E3:e | "
     "A2:e D3+F3:e A2:e C3+E3:e | A2:e C3+E3:e A2:e C3+E3:e | "
     "E3:e G#3+B3:e E3:e G#3+B3:e | A2:e D3+F3:e E3:e E2:e | A2+E3:h"),

    ("44. Arabesque No. 1 (Debussy).mid", "Arabesque No. 1 (Debussy)", 76, (4, 4), E_MAJOR,
     "r:h B4:e G#4:e E4:e G#4:e | B4:e E5:e G#5:e B5:e G#5:e E5:e B4:e G#4:e | "
     "A4:e C#5:e E5:e A5:e F#5:e D#5:e B4:e F#4:e | G#4:e B4:e E5:e G#5:e E5:e B4:e G#4:e E4:e | "
     "C#5:q B4:q A4:q G#4:q | F#4:q G#4:q A4:h | "
     "B4:e E5:e G#5:e B5:e G#5:e E5:e B4:e G#4:e | A4:e C#5:e F#5:e A5:e F#5:e D#5:e B4:e F#4:e | "
     "G#5:q F#5:q E5:q D#5:q | C#5:q B4:q A4:q G#4:q | "
     "F#4:e A4:e C#5:e F#5:e E5:e B4:e G#4:e E4:e | G#4+B4+E5:w",
     "E2:e B2:e G#3:e B3:e E3:h | E2:e B2:e G#3:e B3:e E3:h | "
     "A2:e E3:e A3:e C#4:e B2:e F#3:e B3:e D#4:e | E2:e B2:e G#3:e B3:e E3:h | "
     "A2:e E3:e A3:e B3:e E3:h | B2:e F#3:e B3:e D#3:e B2:h | "
     "E2:e B2:e G#3:e B3:e E3:h | F#2:e C#3:e A3:e C#4:e B2:e F#3:e B3:e D#4:e | "
     "E2:e B2:e G#3:e B3:e B2:h | A2:e E3:e C#4:e B3:e E3:h | "
     "A2:e E3:e A3:e C#4:e B2:e F#3:e B3:e D#4:e | E2+B2+E3:w"),

    ("45. Clair de Lune (Debussy).mid", "Clair de Lune (Debussy)", 54, (9, 8), DB_MAJOR,
     "r:q. r:q Ab5:e F5:q. | F5:e Eb5:e F5:e Eb5:q. Eb5:e Db5:e Eb5:e | "
     "Db5:q. Db5:e C5:e Db5:e C5:q. | C5:e Bb4:e C5:e Bb4:q. Bb4:e Ab4:e Bb4:e | "
     "Ab4:q. Ab4:e Gb4:e Ab4:e Gb4:q. | Gb4:e F4:e Gb4:e F4:h. | "
     "r:q. r:q Ab5:e F5:q. | F5:e Eb5:e F5:e Eb5:q. Eb5:e Ab5:e F5:e | "
     "Gb5:q. Gb5:e F5:e Gb5:e F5:q. | F5:e Eb5:e F5:e Eb5:q. Eb5:e Db5:e Eb5:e | "
     "Db5:q. C5:q. Bb4:q. | Ab4:h. Ab4:q.",
     "r:h. r:q. | F2+C3+Ab3:h. F2+C3+Ab3:q. | "
     "Gb2+Db3+Bb3:h. Eb2+Bb2+Gb3:q. | Ab2+Eb3+C4:h. Gb2+Db3+Bb3:q. | "
     "F2+C3+Ab3:h. Eb2+Bb2+Gb3:q. | Db2+Ab2+F3:h. Db2+Ab2+F3:q. | "
     "Db2+Ab2+F3:h. F2+C3+Ab3:q. | Gb2+Db3+Bb3:h. Eb2+Bb2+Gb3:q. | "
     "Ab2+Eb3+C4:h. Db3+Ab3+Db4:q. | Gb2+Db3+Bb3:h. C3+G3+Eb4:q. | "
     "Ab2+Eb3+C4:h. Ab2+Eb3+Gb3:q. | Db2+Ab2+F3:h. Db2+Ab2+F3:q."),

    ("46. Prelude in C# minor (Rachmaninoff, Op. 3 No. 2).mid", "Prelude in C# minor (Rachmaninoff, Op. 3 No. 2)", 60, (4, 4), CS_MINOR,
     "r:h A4+C#5+E5:q G#4+B#4+D#5:q | G#4+C#5+E5:w | r:h A4+C#5+F#5:q G#4+B#4+F#5:q | G#4+C#5+E5:w | "
     "r:h E5+G#5+C#6:q D#5+G#5+B#5:q | E5+G#5+C#6:w | C#5+E5+A5:h B4+D#5+G#5:h | A4+C#5+F#5:h G#4+B#4+D#5:h | "
     "G#4+C#5+E5:q A4+C#5+F#5:q G#4+B#4+F#5:q E4+G#4+E5:q | F#4+A4+D#5:h G#4+B#4+D#5:h | "
     "G#4+C#5+E5:h F#4+A4+D#5:h | G#4+C#5+E5:w",
     "A2+A3:q G#2+G#3:q C#2+C#3:h | C#2+C#3:w | F#2+F#3:q G#2+G#3:q C#2+C#3:h | C#2+C#3:w | "
     "C#3:q G#2:q C#2+C#3:h | C#2+C#3:w | A2+A3:h G#2+G#3:h | F#2+F#3:h G#2+G#3:h | "
     "C#3:q F#2:q G#2:q C#3:q | A2:h G#2:h | C#3:h G#2:h | C#2+C#3:w"),

    ("47. Consolation No. 3 (Liszt).mid", "Consolation No. 3 (Liszt)", 66, (4, 4), DB_MAJOR,
     "r:w | r:h. F5:q | F5:h Eb5:q Db5:q | Bb4:h C5:h | Db5:h. Eb5:q | "
     "F5:h Gb5:q F5:q | Eb5:h Db5:h | C5:h. Ab4:q | F5:h Eb5:q Db5:q | "
     "Bb4:h Ab4:q Gb4:q | F4:h Gb4:q Ab4:q | Db5:w",
     "Db2:e Ab2:e F3:e Db3:e Ab2:e F3:e Db3:e Ab2:e | Db2:e Ab2:e F3:e Db3:e Ab2:e F3:e Db3:e Ab2:e | "
     "Db2:e Ab2:e F3:e Db3:e Ab2:e Gb3:e C3:e Ab2:e | Gb2:e Db3:e Bb3:e Db3:e Ab2:e Eb3:e C4:e Eb3:e | "
     "Db2:e Ab2:e F3:e Db3:e Ab2:e F3:e Db3:e Ab2:e | Db2:e Ab2:e F3:e Db3:e Bb2:e F3:e Db4:e F3:e | "
     "Eb2:e Bb2:e G3:e Bb2:e Ab2:e Eb3:e Ab3:e Eb3:e | Ab2:e Eb3:e C4:e Eb3:e Ab2:e Eb3:e C4:e Eb3:e | "
     "Db2:e Ab2:e F3:e Db3:e Ab2:e Gb3:e C3:e Ab2:e | Gb2:e Db3:e Bb3:e Db3:e Eb2:e Bb2:e Gb3:e Bb2:e | "
     "Ab2:e Db3:e F3:e Db3:e Ab2:e Eb3:e C4:e Eb3:e | Db2+Ab2+Db3:w"),

    ("48. Fantaisie-Impromptu (Chopin, Op. 66).mid", "Fantaisie-Impromptu (Chopin, Op. 66)", 72, (4, 4), DB_MAJOR,
     "r:w | F5:h Eb5:q Db5:q | Db5:q C5:q Bb4:q Ab4:q | Bb4:h C5:h | Db5:h. F5:q | "
     "Ab5:h Gb5:q F5:q | Eb5:h Db5:q C5:q | Bb4:h Ab4:h | F5:h Eb5:q Db5:q | "
     "Gb5:h F5:q Eb5:q | Db5:h C5:h | Db5:w",
     "Db2:e Ab2:e F3:e Ab2:e Db3:e Ab2:e F3:e Ab2:e | Db2:e Ab2:e F3:e Ab2:e Ab2:e Eb3:e C4:e Eb3:e | "
     "Bb2:e F3:e Db4:e F3:e F2:e C3:e Ab3:e C3:e | Gb2:e Db3:e Bb3:e Db3:e Ab2:e Eb3:e C4:e Eb3:e | "
     "Db2:e Ab2:e F3:e Ab2:e Db3:e Ab2:e F3:e Ab2:e | Ab2:e Eb3:e C4:e Eb3:e Bb2:e F3:e Db4:e F3:e | "
     "Eb2:e Bb2:e G3:e Bb2:e Ab2:e Eb3:e C4:e Eb3:e | Gb2:e Db3:e Bb3:e Db3:e Ab2:e Eb3:e C4:e Eb3:e | "
     "Db2:e Ab2:e F3:e Ab2:e Ab2:e Eb3:e C4:e Eb3:e | Gb2:e Db3:e Bb3:e Db3:e Eb2:e Bb2:e Gb3:e Bb2:e | "
     "Ab2:e Db3:e F3:e Db3:e Ab2:e Eb3:e C4:e Eb3:e | Db2+Ab2+Db3:w"),
]


def main():
    assert len(SONGS) == 48, f"Expected 48 starter songs, got {len(SONGS)}"
    os.makedirs(OUT_DIR, exist_ok=True)
    expected_files = {s[0] for s in SONGS}
    for existing in os.listdir(OUT_DIR):
        if existing.lower().endswith(".mid") and existing not in expected_files:
            os.remove(os.path.join(OUT_DIR, existing))

    total_bytes = 0
    for file_name, title, bpm, meter, key, right, left in SONGS:
        bars = write_song(file_name, title, bpm, meter, key, right, left)
        size = os.path.getsize(os.path.join(OUT_DIR, file_name))
        total_bytes += size
        print(f"{file_name}: {bars} bars ({size} bytes)")
    print(f"Generated {len(SONGS)} starter songs ({total_bytes} bytes total).")


if __name__ == "__main__":
    main()
