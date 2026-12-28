using System.Globalization;
using System.Text;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;

namespace Stavefall.Core.Tests.Properties;

/// <summary>Domain-specific generators and shrinkers for Stavefall Core &amp; MIDI models.</summary>
internal static class StavefallGenerators
{
    public static Gen<(int Ppqn, TempoChange[] Tempos)> TempoMapWithPpqn(bool allowEmpty = true, bool allowDelayedFirst = true)
        => new(
            (rng, _) =>
            {
                int ppqn = rng.Choose<int>([24, 96, 240, 480, 960]);
                if (allowEmpty && rng.NextBool(0.15))
                {
                    return (ppqn, []);
                }

                int count = rng.NextInt(1, 5);
                var result = new TempoChange[count];
                long tick = allowDelayedFirst && rng.NextBool(0.5) ? rng.NextLong(1, ppqn * 4L) : 0L;
                double timeMs = tick > 0 ? tick * 500.0 / ppqn : 0.0;
                for (int i = 0; i < count; i++)
                {
                    long usPerQ = rng.NextLong(150_000, 1_500_000);
                    double bpm = 60_000_000.0 / usPerQ;
                    result[i] = new TempoChange(tick, timeMs, usPerQ, bpm);
                    long stepTicks = rng.NextLong(Math.Max(1, ppqn / 4), ppqn * 8L);
                    tick += stepTicks;
                    timeMs += stepTicks * usPerQ / (ppqn * 1000.0);
                }

                return (ppqn, result);
            },
            pair => pair.Tempos.Length > 1 ? [(pair.Ppqn, pair.Tempos[..1]), (pair.Ppqn, pair.Tempos[..(pair.Tempos.Length - 1)])] : [],
            pair => $"TempoMap(ppqn={pair.Ppqn}, count={pair.Tempos.Length}, firstTick={(pair.Tempos.Length > 0 ? pair.Tempos[0].Tick : -1)})");

    public static Gen<TempoChange[]> TempoMap(bool allowEmpty = true, bool allowDelayedFirst = true)
        => TempoMapWithPpqn(allowEmpty, allowDelayedFirst).Select(static p => p.Tempos);

    public static Gen<SongModel> RandomSong(
        int minNotes = 1,
        int maxNotes = 48,
        int minTracks = 1,
        int maxTracks = 4,
        bool includeChords = true,
        bool includeUnisons = false,
        bool includeFingerings = false)
        => new(
            (rng, size) =>
            {
                int trackCount = rng.NextInt(minTracks, maxTracks);
                int cappedMax = Math.Max(minNotes, Math.Min(maxNotes, minNotes + ((maxNotes - minNotes) * Math.Min(size, 100) / 100)));
                int noteCount = rng.NextInt(minNotes, cappedMax);
                int ppqn = rng.Choose<int>([96, 240, 480, 960]);
                sbyte keyFifths = (sbyte)rng.NextInt(-7, 7);
                bool keyIsMinor = rng.NextBool();
                int num = rng.Choose<int>([2, 3, 4, 6]);
                int den = num == 6 ? 8 : 4;
                long barTicks = (long)num * ppqn * 4 / den;

                var notes = new SongNote[noteCount];
                long tick = 0;
                for (int i = 0; i < noteCount; i++)
                {
                    bool sameOnset = i > 0 && includeChords && rng.NextBool(0.32);
                    if (!sameOnset && i > 0)
                    {
                        tick += rng.NextLong(ppqn / 4, ppqn * 2);
                    }

                    int track = rng.NextInt(0, trackCount - 1);
                    int channel = track == 9 ? 10 : (track & 0x0F);
                    int pitch = sameOnset && includeUnisons && rng.NextBool(0.4)
                        ? notes[i - 1].NoteNumber
                        : rng.NextInt(28, 96);
                    long dur = rng.NextLong(Math.Max(1, ppqn / 8), barTicks + ppqn);
                    double startMs = tick * 500.0 / ppqn;
                    double durMs = dur * 500.0 / ppqn;
                    HandAssignment hand = trackCount == 1
                        ? (pitch >= 60 ? HandAssignment.Right : HandAssignment.Left)
                        : (track % 2 == 0 ? HandAssignment.Right : HandAssignment.Left);

                    notes[i] = new SongNote(i, track, channel, pitch, rng.NextInt(40, 127), tick, dur, startMs, durMs, hand);
                }

                Dictionary<int, byte>? fingerings = null;
                if (includeFingerings)
                {
                    fingerings = [];
                    for (int i = 0; i < notes.Length; i++)
                    {
                        if (rng.NextBool(0.4))
                        {
                            fingerings[i] = (byte)rng.NextInt(1, 5);
                        }
                    }
                }

                return BuildSongFromNotes("prop-song", ppqn, trackCount, notes, keyFifths, keyIsMinor, num, den, fingerings);
            },
            ShrinkSong,
            song => $"Song(notes={song.Notes.Count}, tracks={song.Tracks.Count}, bars={song.Bars.Count}, ppqn={song.Ppqn})");

    public static SongModel BuildSongFromNotes(
        string id,
        int ppqn,
        int trackCount,
        SongNote[] notes,
        sbyte keyFifths = 0,
        bool keyIsMinor = false,
        int numerator = 4,
        int denominator = 4,
        IReadOnlyDictionary<int, byte>? noteFingerings = null)
    {
        var tracks = new SongTrack[trackCount];
        for (int t = 0; t < trackCount; t++)
        {
            int count = 0;
            int minP = 127;
            int maxP = 0;
            long sumP = 0;
            HandAssignment hand = HandAssignment.Ignored;
            for (int i = 0; i < notes.Length; i++)
            {
                if (notes[i].TrackIndex == t)
                {
                    count++;
                    sumP += notes[i].NoteNumber;
                    minP = Math.Min(minP, notes[i].NoteNumber);
                    maxP = Math.Max(maxP, notes[i].NoteNumber);
                    hand = notes[i].DefaultHand;
                }
            }

            tracks[t] = new SongTrack(
                t,
                $"Track {t + 1}",
                count,
                0,
                count > 0 ? (double)sumP / count : 0.0,
                count > 0 ? minP : 0,
                count > 0 ? maxP : 0,
                count > 0 ? hand : HandAssignment.Ignored);
        }

        long barTicks = Math.Max(1L, (long)numerator * ppqn * 4 / Math.Max(1, denominator));
        long maxEndTick = notes.Length > 0 ? notes.Max(static n => n.StartTick + n.DurationTicks) : barTicks;
        long totalTicks = Math.Max(barTicks, maxEndTick);
        int barCount = Math.Max(1, (int)((totalTicks + barTicks - 1) / barTicks));
        var bars = new BarMarker[barCount];
        double barMs = barTicks * 500.0 / ppqn;
        for (int b = 0; b < barCount; b++)
        {
            bars[b] = new BarMarker(b + 1, b * barTicks, barTicks, b * barMs, (b + 1) * barMs, numerator, denominator);
        }

        return new SongModel(
            id,
            id,
            $"{id}.mid",
            trackCount > 1 ? 1 : 0,
            ppqn,
            barCount * barMs,
            totalTicks,
            0,
            tracks,
            notes,
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, numerator, denominator)],
            [new KeySignatureChange(0, 0.0, keyFifths, keyIsMinor)],
            bars)
        {
            NoteFingerings = noteFingerings
        };
    }

    public static IEnumerable<SongModel> ShrinkSong(SongModel song)
    {
        if (song.Notes.Count <= 1)
        {
            yield break;
        }

        int half = Math.Max(1, song.Notes.Count / 2);
        yield return SliceSong(song, half);
        yield return SliceSong(song, song.Notes.Count - 1);
    }

    private static SongModel SliceSong(SongModel song, int newCount)
    {
        var sliced = new SongNote[newCount];
        for (int i = 0; i < newCount; i++)
        {
            sliced[i] = song.Notes[i] with
            {
                Index = i
            };
        }

        Dictionary<int, byte>? fing = null;
        if (song.NoteFingerings is { Count: > 0 })
        {
            fing = [];
            foreach (KeyValuePair<int, byte> kvp in song.NoteFingerings)
            {
                if (kvp.Key >= 0 && kvp.Key < newCount)
                {
                    fing[kvp.Key] = kvp.Value;
                }
            }
        }

        KeySignatureChange ks = song.KeySignatures.Count > 0 ? song.KeySignatures[0] : new KeySignatureChange(0, 0, 0, false);
        TimeSignatureChange ts = song.TimeSignatures.Count > 0 ? song.TimeSignatures[0] : new TimeSignatureChange(0, 0, 4, 4);
        return BuildSongFromNotes(song.Id, song.Ppqn, Math.Max(1, song.Tracks.Count), sliced, ks.Fifths, ks.IsMinor, ts.Numerator, ts.Denominator, fing);
    }

    public static Gen<byte[]> ValidSmfBytes(int minTracks = 1, int maxTracks = 6, int maxNotesPerTrack = 16, bool allowUnclosedNotes = true, bool allowCc64 = true)
        => new(
            (rng, _) =>
            {
                int trackCount = rng.NextInt(minTracks, maxTracks);
                int format = trackCount == 1 ? rng.NextInt(0, 1) : 1;
                ushort ppqn = (ushort)rng.Choose<int>([96, 240, 480]);

                using var ms = new MemoryStream();
                WriteAscii(ms, "MThd");
                WriteBE32(ms, 6);
                WriteBE16(ms, (ushort)format);
                WriteBE16(ms, (ushort)trackCount);
                WriteBE16(ms, ppqn);

                for (int t = 0; t < trackCount; t++)
                {
                    using var trk = new MemoryStream();
                    if (t == 0 && rng.NextBool(0.5))
                    {
                        // Track name: occasionally Latin-1 bytes (e.g. "Für Elise" 0xFC)
                        byte[] nameBytes = rng.NextBool(0.5)
                            ? [0x46, 0xFC, 0x72, 0x20, 0x45, 0x6C, 0x69, 0x73, 0x65]
                            : Encoding.UTF8.GetBytes($"Track {t + 1}");
                        WriteVlq(trk, 0);
                        trk.WriteByte(0xFF);
                        trk.WriteByte(0x03);
                        WriteVlq(trk, nameBytes.Length);
                        trk.Write(nameBytes);
                    }

                    bool isDrumTrack = trackCount > 1 && t == trackCount - 1 && rng.NextBool(0.25);
                    int ch = isDrumTrack ? 9 : (t == 9 ? 10 : (t & 0x0F));
                    int notes = rng.NextInt(1, maxNotesPerTrack);
                    for (int n = 0; n < notes; n++)
                    {
                        byte pitch = (byte)rng.NextInt(36, 90);
                        byte vel = (byte)rng.NextInt(40, 127);
                        int delta = n == 0 ? 0 : rng.NextInt(1, 240);
                        if (allowCc64 && !isDrumTrack && n % 4 == 0 && rng.NextBool(0.5))
                        {
                            WriteVlq(trk, 0);
                            trk.WriteByte((byte)(0xB0 | ch));
                            trk.WriteByte(64);
                            trk.WriteByte(rng.NextBool() ? (byte)127 : (byte)0);
                        }

                        WriteVlq(trk, delta);
                        trk.WriteByte((byte)(0x90 | ch));
                        trk.WriteByte(pitch);
                        trk.WriteByte(vel);

                        bool leaveUnclosed = allowUnclosedNotes && n == notes - 1 && rng.NextBool(0.3);
                        if (!leaveUnclosed)
                        {
                            WriteVlq(trk, rng.NextInt(10, 240));
                            trk.WriteByte((byte)(0x80 | ch));
                            trk.WriteByte(pitch);
                            trk.WriteByte(0);
                        }
                    }

                    WriteVlq(trk, 0);
                    trk.WriteByte(0xFF);
                    trk.WriteByte(0x2F);
                    trk.WriteByte(0x00);

                    byte[] tb = trk.ToArray();
                    WriteAscii(ms, "MTrk");
                    WriteBE32(ms, (uint)tb.Length);
                    ms.Write(tb);
                }

                return ms.ToArray();
            },
            format: b => $"SMF({b.Length} bytes)");

    public static Gen<byte[]> FuzzSmfBytes()
        => new(
            (rng, size) =>
            {
                int len = rng.NextInt(0, Math.Max(32, size * 4));
                byte[] bytes = new byte[len];
                rng.NextBytes(bytes);
                if (len >= 22 && rng.NextBool(0.6))
                {
                    Encoding.ASCII.GetBytes("MThd").CopyTo(bytes, 0);
                    bytes[4] = 0;
                    bytes[5] = 0;
                    bytes[6] = 0;
                    bytes[7] = 6;
                    bytes[8] = 0;
                    bytes[9] = (byte)rng.NextInt(0, 2);
                    bytes[10] = 0;
                    bytes[11] = (byte)rng.NextInt(0, 4);
                    bytes[12] = 0x01;
                    bytes[13] = 0xE0;
                    Encoding.ASCII.GetBytes("MTrk").CopyTo(bytes, 14);
                    int trkLen = len - 22;
                    bytes[18] = (byte)(trkLen >> 24);
                    bytes[19] = (byte)(trkLen >> 16);
                    bytes[20] = (byte)(trkLen >> 8);
                    bytes[21] = (byte)trkLen;
                }

                return bytes;
            },
            bytes => Gen.ShrinkArray(bytes, 0, static b => b > 0 ? [(byte)0] : []));

    public static byte[] BuildMultiTrackSmf(int trackCount, int notesPerTrack, int padSysExBytesPerTrack = 0, int ppqn = 480)
    {
        using var ms = new MemoryStream();
        WriteAscii(ms, "MThd");
        WriteBE32(ms, 6);
        WriteBE16(ms, trackCount > 1 ? (ushort)1 : (ushort)0);
        WriteBE16(ms, (ushort)trackCount);
        WriteBE16(ms, (ushort)ppqn);

        for (int t = 0; t < trackCount; t++)
        {
            using var trk = new MemoryStream();
            int ch = t == 9 ? 10 : (t & 0x0F);
            if (padSysExBytesPerTrack > 0)
            {
                WriteVlq(trk, 0);
                trk.WriteByte(0xF0);
                WriteVlq(trk, padSysExBytesPerTrack);
                for (int p = 0; p < padSysExBytesPerTrack - 1; p++)
                {
                    trk.WriteByte(0x00);
                }

                trk.WriteByte(0xF7);
            }

            for (int i = 0; i < notesPerTrack; i++)
            {
                byte pitch = (byte)(48 + (((t * 5) + i) % 36));
                WriteVlq(trk, 0);
                trk.WriteByte((byte)(0x90 | ch));
                trk.WriteByte(pitch);
                trk.WriteByte(90);
                WriteVlq(trk, 60);
                trk.WriteByte((byte)(0x80 | ch));
                trk.WriteByte(pitch);
                trk.WriteByte(0);
            }

            WriteVlq(trk, 0);
            trk.WriteByte(0xFF);
            trk.WriteByte(0x2F);
            trk.WriteByte(0x00);

            byte[] tb = trk.ToArray();
            WriteAscii(ms, "MTrk");
            WriteBE32(ms, (uint)tb.Length);
            ms.Write(tb);
        }

        return ms.ToArray();
    }

    public static Gen<AppSettings> ExtremeAppSettings()
        => new(
            (rng, _) => new AppSettings
            {
                SplitPoint = rng.NextInt(-200, 300),
                LatencyOffsetMs = rng.NextInt(0, 6) switch
                {
                    0 => double.NaN,
                    1 => double.PositiveInfinity,
                    2 => double.NegativeInfinity,
                    _ => rng.NextDouble(-1000.0, 1000.0)
                },
                PerfectMs = rng.NextInt(-100, 1000),
                GoodMs = rng.NextInt(-100, 1500),
                OkMs = rng.NextInt(-100, 3000),
                FallSpeed = rng.NextInt(0, 6) switch
                {
                    0 => double.NaN,
                    1 => double.PositiveInfinity,
                    2 => double.NegativeInfinity,
                    _ => rng.NextDouble(-3.0, 10.0)
                },
                OutputMode = (MidiOutputMode)rng.NextInt(-3, 12),
                PracticeMode = (PracticeMode)rng.NextInt(-3, 10),
                ViewMode = (PracticeViewMode)rng.NextInt(-3, 10),
                QuantizationGrid = (QuantizationGrid)rng.NextInt(-3, 40),
                DefaultHandSize = (HandSize)rng.NextInt(-3, 12),
                DefaultAutoFingeringDepth = rng.NextInt(-10, 25),
                PlayModeStartReadiness = (PlayModeStartReadiness)rng.NextInt(-3, 8),
                PlayModeCountdownSeconds = rng.NextInt(-10, 40),
                LibrarySortOrder = (LibrarySortOrder)rng.NextInt(-3, 20),
                TextScalePercent = rng.NextInt(-50, 400),
                Theme = rng.Choose<string>(["System", "Light", "Dark", "", "   ", "InvalidTheme"]),
                RightHandColor = rng.Choose<string>(["#2563EB", "#123456", "not-hex", "", "#GG0000"]),
                LeftHandColor = rng.Choose<string>(["#16A34A", "#ABCDEF", "xyz", "", "#123"]),
                LanguageTag = rng.Choose<string?>([null, "", "   ", "en-US", "ar-SA", "ja-JP"])
            },
            format: s => $"AppSettings(Split={s.SplitPoint}, Lat={s.LatencyOffsetMs}, P/G/O={s.PerfectMs}/{s.GoodMs}/{s.OkMs}, Fall={s.FallSpeed})");

    public static string BuildPartwiseMusicXml(int partCount, string noteBodyXml = "<note><pitch><step>C</step><octave>4</octave></pitch><duration>4</duration></note>")
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?><score-partwise version=\"3.1\"><part-list>");
        for (int p = 1; p <= partCount; p++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<score-part id=\"P{p}\"><part-name>Part {p}</part-name></score-part>");
        }

        sb.Append("</part-list>");
        for (int p = 1; p <= partCount; p++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<part id=\"P{p}\"><measure number=\"1\"><attributes><divisions>1</divisions><time><beats>4</beats><beat-type>4</beat-type></time></attributes>{noteBodyXml}</measure></part>");
        }

        sb.Append("</score-partwise>");
        return sb.ToString();
    }

    private static void WriteAscii(Stream stream, string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            stream.WriteByte((byte)text[i]);
        }
    }

    private static void WriteBE16(Stream stream, ushort value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static void WriteBE32(Stream stream, uint value)
    {
        stream.WriteByte((byte)(value >> 24));
        stream.WriteByte((byte)(value >> 16));
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static void WriteVlq(Stream stream, int value)
    {
        uint v = (uint)Math.Max(0, value);
        Span<byte> buf = stackalloc byte[4];
        int idx = 3;
        buf[idx] = (byte)(v & 0x7Fu);
        while ((v >>= 7) != 0)
        {
            buf[--idx] = (byte)((v & 0x7Fu) | 0x80u);
        }

        stream.Write(buf[idx..]);
    }
}
