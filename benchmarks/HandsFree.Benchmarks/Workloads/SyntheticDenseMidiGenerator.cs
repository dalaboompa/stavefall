using System.Security.Cryptography;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;

namespace HandsFree.Benchmarks.Workloads;

/// <summary>
/// Deterministic, non-copyrighted Type 1 SMF generator producing a 240-bar dense repertoire
/// workload (~6,300 notes, 480 PPQN, tempo/meter/key changes, chords with harmonic seconds,
/// 32nd-note ornaments, and barline-crossing ties) without modifying <c>samples/</c>.
/// </summary>
internal static class SyntheticDenseMidiGenerator
{
    internal const int Ppqn = 480;
    internal const int TotalBars = 240;

    private static readonly int[] TempoCycleUs =
    [
        500_000, // 120 BPM
        625_000, // 96 BPM
        454_545, // 132 BPM
        714_286, // 84 BPM
        416_667  // 144 BPM
    ];

    private static readonly (byte Num, byte Den)[] MeterCycle =
    [
        (4, 4),
        (3, 4),
        (6, 8),
        (5, 4),
        (4, 4),
        (3, 4),
        (6, 8),
        (4, 4),
        (5, 4),
        (3, 4),
        (6, 8),
        (4, 4)
    ];

    private static readonly sbyte[] KeyCycle =
    [
        0,  // C major
        2,  // D major
        -3, // Eb major
        4,  // E major
        -5, // Db major
        1,  // G major
        -2, // Bb major
        3,  // A major
        -4, // Ab major
        0   // C major
    ];

    private static readonly int[] ScaleOffsets = [0, 2, 4, 5, 7, 9, 11, 12];

    internal static string EnsureGeneratedFile(string outputPath)
    {
        string fullPath = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] bytes = GenerateBytes();
        if (File.Exists(fullPath))
        {
            byte[] existing = File.ReadAllBytes(fullPath);
            if (CryptographicOperations.FixedTimeEquals(SHA256.HashData(existing), SHA256.HashData(bytes)))
            {
                return fullPath;
            }
        }

        File.WriteAllBytes(fullPath, bytes);
        return fullPath;
    }

    internal static byte[] GenerateBytes()
    {
        var rhBuilder = new TrackEventBuilder(0);
        var lhBuilder = new TrackEventBuilder(1);

        rhBuilder.AddMeta(0, new SequenceTrackNameEvent("Right Hand"));
        lhBuilder.AddMeta(0, new SequenceTrackNameEvent("Left Hand"));

        long currentTick = 0;
        byte currentNum = 4;
        byte currentDen = 4;

        for (int barIndex = 0; barIndex < TotalBars; barIndex++)
        {
            int barNumber = barIndex + 1;

            // 12 meter changes (every 20 bars, starting at bar 1)
            if (barIndex % 20 == 0)
            {
                int meterIdx = (barIndex / 20) % MeterCycle.Length;
                (currentNum, currentDen) = MeterCycle[meterIdx];
                rhBuilder.AddMeta(currentTick, new TimeSignatureEvent(currentNum, currentDen));
            }

            // 16 tempo changes (every 15 bars, starting at bar 1)
            if (barIndex % 15 == 0)
            {
                int tempoIdx = (barIndex / 15) % TempoCycleUs.Length;
                rhBuilder.AddMeta(currentTick, new SetTempoEvent(TempoCycleUs[tempoIdx]));
            }

            // 10 key signature changes (every 24 bars, written identically on Track 0 and Track 1)
            if (barIndex % 24 == 0)
            {
                int keyIdx = (barIndex / 24) % KeyCycle.Length;
                sbyte fifths = KeyCycle[keyIdx];
                rhBuilder.AddMeta(currentTick, new KeySignatureEvent(fifths, 0));
                lhBuilder.AddMeta(currentTick, new KeySignatureEvent(fifths, 0));
            }

            long barTicks = (long)currentNum * (Ppqn * 4L / currentDen);
            int transpose = (barIndex / 8) % 5; // stays strictly inside treble/bass piano ranges
            bool isFinalBar = barNumber == TotalBars;

            EmitRightHandBar(rhBuilder, barIndex, currentTick, barTicks, transpose, isFinalBar);
            EmitLeftHandBar(lhBuilder, barIndex, currentTick, barTicks, transpose, isFinalBar);

            currentTick += barTicks;
        }

        var midiFile = new MidiFile(rhBuilder.BuildTrackChunk(), lhBuilder.BuildTrackChunk())
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(Ppqn)
        };

        using var ms = new MemoryStream();
        midiFile.Write(ms, MidiFileFormat.MultiTrack);
        return ms.ToArray();
    }

    private static void EmitRightHandBar(
        TrackEventBuilder rh,
        int barIndex,
        long barStart,
        long barTicks,
        int transpose,
        bool isFinalBar)
    {
        int root = 67 + transpose; // G4..B4 range
        long cursor = barStart;
        long barEnd = barStart + barTicks;

        // Every 8th bar: 32nd-note turn/ornament (4 x 60 ticks = 240 ticks) + chromatic passing + chord with second
        if (barIndex % 8 == 0)
        {
            int[] ornament = [root + 5, root + 7, root + 5, root + 4];
            for (int i = 0; i < ornament.Length; i++)
            {
                rh.AddNote(cursor, 55, ornament[i], 96);
                cursor += 60;
            }

            // Dotted quarter + eighth figure
            rh.AddNote(cursor, 340, root + 2, 92);
            cursor += 360;
            rh.AddNote(cursor, 110, root + 3, 88);
            cursor += 120;
        }
        else
        {
            // Opening 3-note chord containing a harmonic second (e.g. [root, root+2, root+7] or [root+4, root+5, root+9])
            int secondBase = (barIndex % 2 == 0) ? root : root + 4;
            int secondTop = (barIndex % 2 == 0) ? secondBase + 2 : secondBase + 1;
            int fifthTop = secondBase + 7;
            long chordDur = Math.Min(460, barTicks / 3);
            rh.AddNote(cursor, chordDur, secondBase, 92);
            rh.AddNote(cursor, chordDur, secondTop, 90);
            rh.AddNote(cursor, chordDur, fifthTop, 94);
            cursor += 480;
        }

        // Fill middle of the bar with 16th-note melodic runs + an internal harmonic second dyad
        int step = 0;
        long reserveEnd = (!isFinalBar && barIndex % 4 == 3) ? 240 : 120;
        while (cursor + 120 <= barEnd - reserveEnd)
        {
            int degree = (barIndex + step) % ScaleOffsets.Length;
            int pitch = root + ScaleOffsets[degree];
            if (step % 5 == 2)
            {
                // Harmonic second dyad on 16th/8th
                rh.AddNote(cursor, 110, pitch, 86);
                rh.AddNote(cursor, 110, pitch + ((step % 2 == 0) ? 2 : 1), 84);
            }
            else
            {
                rh.AddNote(cursor, 110, pitch, 88);
            }

            cursor += 120;
            step++;
        }

        // Remaining tail of bar
        if (!isFinalBar && barIndex % 4 == 3 && cursor < barEnd)
        {
            // Barline-crossing tie: starts inside this bar and crosses 360 ticks into next bar
            long tailTicks = barEnd - cursor;
            rh.AddNote(cursor, tailTicks + 360, root + 12, 90);
        }
        else if (cursor < barEnd)
        {
            long dur = Math.Max(60, (barEnd - cursor) - 10);
            rh.AddNote(cursor, dur, root + 7, 86);
        }
    }

    private static void EmitLeftHandBar(
        TrackEventBuilder lh,
        int barIndex,
        long barStart,
        long barTicks,
        int transpose,
        bool isFinalBar)
    {
        int bassRoot = 43 + transpose; // G2..B2 range (mean ~48, clearly Left Hand)
        int[] alberti = [bassRoot, bassRoot + 7, bassRoot + 4, bassRoot + 7];
        long cursor = barStart;
        long barEnd = barStart + barTicks;

        // Every 6th bar: sustained bass octave/fifth crossing the barline (when not final bar)
        if (!isFinalBar && barIndex % 6 == 2)
        {
            // First half in 8th/16th broken pattern, second half sustained across barline
            long splitPoint = barStart + (barTicks / 2);
            int idx = 0;
            while (cursor + 240 <= splitPoint)
            {
                lh.AddNote(cursor, 220, alberti[idx % alberti.Length], 80);
                cursor += 240;
                idx++;
            }

            long crossDur = (barEnd - cursor) + 360;
            lh.AddNote(cursor, crossDur, bassRoot - 12, 85);
            lh.AddNote(cursor, crossDur, bassRoot - 5, 82);
            return;
        }

        // Standard bars: Alberti 8th/16th accompaniment + occasional block triad with second
        int step = 0;
        if (barIndex % 5 == 0)
        {
            long chordDur = Math.Min(450, barTicks / 2);
            lh.AddNote(cursor, chordDur, bassRoot, 82);
            lh.AddNote(cursor, chordDur, bassRoot + 2, 78);
            lh.AddNote(cursor, chordDur, bassRoot + 7, 82);
            cursor += 480;
        }

        while (cursor + 120 <= barEnd)
        {
            long noteStep = (barIndex % 3 == 0) ? 120 : 240;
            if (cursor + noteStep > barEnd)
            {
                noteStep = barEnd - cursor;
            }

            long dur = Math.Max(60, noteStep - 15);
            lh.AddNote(cursor, dur, alberti[step % alberti.Length], 78);
            cursor += noteStep;
            step++;
        }
    }

    private sealed class TrackEventBuilder(int channel)
    {
        private readonly FourBitNumber _channel = (FourBitNumber)channel;
        private readonly List<(long Tick, int Order, int Seq, MidiEvent Event)> _events = [];
        private int _seq;

        public void AddMeta(long tick, MidiEvent metaEvent)
        {
            _events.Add((tick, 0, _seq++, metaEvent));
        }

        public void AddNote(long startTick, long durationTicks, int pitch, int velocity)
        {
            int clampedPitch = Math.Clamp(pitch, 0, 127);
            int clampedVel = Math.Clamp(velocity, 1, 127);
            long endTick = startTick + Math.Max(1, durationTicks);

            var on = new NoteOnEvent((SevenBitNumber)clampedPitch, (SevenBitNumber)clampedVel)
            {
                Channel = _channel
            };
            var off = new NoteOffEvent((SevenBitNumber)clampedPitch, (SevenBitNumber)0)
            {
                Channel = _channel
            };

            _events.Add((startTick, 2, _seq++, on));
            _events.Add((endTick, 1, _seq++, off));
        }

        public TrackChunk BuildTrackChunk()
        {
            _events.Sort(static (a, b) =>
            {
                int cmp = a.Tick.CompareTo(b.Tick);
                if (cmp != 0)
                {
                    return cmp;
                }

                cmp = a.Order.CompareTo(b.Order);
                return cmp != 0 ? cmp : a.Seq.CompareTo(b.Seq);
            });

            var chunk = new TrackChunk();
            long lastTick = 0;
            for (int i = 0; i < _events.Count; i++)
            {
                (long tick, _, _, MidiEvent evt) = _events[i];
                evt.DeltaTime = tick - lastTick;
                lastTick = tick;
                chunk.Events.Add(evt);
            }

            return chunk;
        }
    }
}
