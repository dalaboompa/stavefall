# Starter songs

Stavefall adds these eight pieces to an empty library on its first launch (see `src/Stavefall.App/StarterSongs.cs`).
They are ordered from easiest to hardest.

| # | Piece | Melody | Meter, key | Bars |
|---|---|---|---|---|
| 1 | Mary Had a Little Lamb | Traditional (Lowell Mason, 1830s) | 4/4, C major | 8 |
| 2 | Twinkle Twinkle Little Star | Traditional French melody (18th century) | 4/4, C major | 12 |
| 3 | Ode to Joy | Ludwig van Beethoven, Symphony No. 9 (1824) | 4/4, C major | 16 |
| 4 | Jingle Bells (chorus) | James Lord Pierpont (1857) | 4/4, C major | 16 |
| 5 | Minuet in G | Christian Petzold, BWV Anh. 114 (1725) | 3/4, G major | 16 |
| 6 | Greensleeves | Traditional English (16th century) | 3/4, A minor | 16 |
| 7 | Prelude in C, simplified | J. S. Bach, BWV 846 (1722) | 4/4, C major | 10 |
| 8 | Für Elise, opening | Ludwig van Beethoven, WoO 59 (1810) | 3/8, A minor | 9 |

All melodies are in the public domain. The arrangements (right-hand melody on one track, a slow left hand of one or
two notes per bar on another, so **Hand: Right** practises the tune alone) were written for Stavefall and are covered
by the project's MIT licence.

The MIDI files in this folder are generated. To change a piece, edit
`scripts/make_starter_songs.py` and run it from the repository root:

```
python3 scripts/make_starter_songs.py
```

`StarterSongsTests` checks that every piece imports, keeps the hands apart, and is added only once.
