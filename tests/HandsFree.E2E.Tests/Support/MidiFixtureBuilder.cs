using System.Buffers.Binary;
using System.Text;

namespace HandsFree.E2E.Tests.Support;

internal static class MidiFixtureBuilder
{
    public static byte[] BuildSmf(ushort format, ushort division, params byte[][] trackPayloads)
    {
        using var ms = new MemoryStream();
        WriteHeaderChunk(ms, format, (ushort)trackPayloads.Length, division);
        foreach (byte[] payload in trackPayloads)
        {
            WriteTrackChunk(ms, payload);
        }

        return ms.ToArray();
    }

    public static byte[] BuildTrackPayload(params (long DeltaTicks, byte[] EventBytes)[] events)
    {
        using var ms = new MemoryStream();
        foreach ((long deltaTicks, byte[] eventBytes) in events)
        {
            WriteVlq(ms, deltaTicks);
            ms.Write(eventBytes, 0, eventBytes.Length);
        }

        // End of Track meta event (delta 0, FF 2F 00)
        WriteVlq(ms, 0);
        ms.WriteByte(0xFF);
        ms.WriteByte(0x2F);
        ms.WriteByte(0x00);
        return ms.ToArray();
    }

    public static byte[] TrackName(string name)
    {
        byte[] textBytes = Encoding.ASCII.GetBytes(name);
        using var ms = new MemoryStream();
        ms.WriteByte(0xFF);
        ms.WriteByte(0x03);
        WriteVlq(ms, textBytes.Length);
        ms.Write(textBytes, 0, textBytes.Length);
        return ms.ToArray();
    }

    public static byte[] SetTempo(int microsecondsPerQuarterNote)
    {
        return
        [
            0xFF, 0x51, 0x03,
            (byte)((microsecondsPerQuarterNote >> 16) & 0xFF),
            (byte)((microsecondsPerQuarterNote >> 8) & 0xFF),
            (byte)(microsecondsPerQuarterNote & 0xFF)
        ];
    }

    public static byte[] TimeSignature(byte numerator, byte denominatorPowerOfTwo)
        => [0xFF, 0x58, 0x04, numerator, denominatorPowerOfTwo, 0x18, 0x08];

    public static byte[] KeySignature(sbyte fifths, bool isMinor)
        => [0xFF, 0x59, 0x02, unchecked((byte)fifths), (byte)(isMinor ? 1 : 0)];

    public static byte[] NoteOn(int channelZeroBased, int noteNumber, int velocity)
        => [(byte)(0x90 | (channelZeroBased & 0x0F)), (byte)(noteNumber & 0x7F), (byte)(velocity & 0x7F)];

    public static byte[] NoteOff(int channelZeroBased, int noteNumber, int velocity = 0)
        => [(byte)(0x80 | (channelZeroBased & 0x0F)), (byte)(noteNumber & 0x7F), (byte)(velocity & 0x7F)];

    public static byte[] BuildType1MixedDrumAndMelody()
    {
        byte[] track0 = BuildTrackPayload(
            (0, TrackName("Piano")),
            (0, SetTempo(500_000)),
            (0, NoteOn(0, 60, 80)),
            (480, NoteOff(0, 60)),
            (0, NoteOn(0, 64, 80)),
            (480, NoteOff(0, 64)));

        byte[] track1 = BuildTrackPayload(
            (0, TrackName("PercussionAndFill")),
            (0, NoteOn(0, 67, 85)),
            (0, NoteOn(9, 36, 100)),
            (240, NoteOff(9, 36)),
            (0, NoteOn(9, 38, 100)),
            (240, NoteOff(9, 38)),
            (0, NoteOff(0, 67)),
            (0, NoteOn(9, 42, 90)),
            (240, NoteOff(9, 42)));

        return BuildSmf(1, 480, track0, track1);
    }

    public static byte[] BuildChannel10OnlyMidi()
    {
        byte[] track0 = BuildTrackPayload(
            (0, TrackName("Drums")),
            (0, NoteOn(9, 36, 100)),
            (240, NoteOff(9, 36)),
            (0, NoteOn(9, 38, 95)),
            (240, NoteOff(9, 38)),
            (0, NoteOn(9, 42, 90)),
            (240, NoteOff(9, 42)),
            (0, NoteOn(9, 49, 110)),
            (240, NoteOff(9, 49)));

        return BuildSmf(0, 480, track0);
    }

    public static byte[] BuildTruncatedSmf()
    {
        // Valid MThd claiming 1 track, followed by MTrk declaring 100 bytes but cut off mid-event.
        return
        [
            (byte)'M', (byte)'T', (byte)'h', (byte)'d',
            0x00, 0x00, 0x00, 0x06,
            0x00, 0x00,
            0x00, 0x01,
            0x01, 0xE0,
            (byte)'M', (byte)'T', (byte)'r', (byte)'k',
            0x00, 0x00, 0x00, 0x64,
            0x00, 0x90, 0x3C
        ];
    }

    public static byte[] BuildFormat2Smf()
    {
        byte[] track0 = BuildTrackPayload(
            (0, NoteOn(0, 60, 80)),
            (480, NoteOff(0, 60)));

        return BuildSmf(2, 480, track0);
    }

    public static byte[] BuildSmpteDivisionSmf()
    {
        byte[] track0 = BuildTrackPayload(
            (0, NoteOn(0, 60, 80)),
            (480, NoteOff(0, 60)));

        // 0xE728 => bit 15 set (-25 fps, 40 ticks/frame SMPTE time division)
        return BuildSmf(0, 0xE728, track0);
    }

    public static byte[] BuildMetaOnlyZeroNoteSmf()
    {
        byte[] track0 = BuildTrackPayload(
            (0, TrackName("MetaOnly")),
            (0, SetTempo(500_000)),
            (0, TimeSignature(4, 2)),
            (0, KeySignature(0, false)));

        return BuildSmf(0, 480, track0);
    }

    public static byte[] BuildNoteOnVelZeroAndZeroTickStaccatoWithoutMeta()
    {
        byte[] track0 = BuildTrackPayload(
            // Zero-duration staccato note at tick 0 (NoteOn followed immediately by NoteOff at delta 0)
            (0, NoteOn(0, 55, 90)),
            (0, NoteOff(0, 55)),
            // Second note at tick 240 terminated via NoteOn with velocity 0
            (240, NoteOn(0, 64, 85)),
            (240, NoteOn(0, 64, 0)));

        return BuildSmf(0, 480, track0);
    }

    public static byte[] BuildSimpleSingleNoteType0(int noteNumber = 60)
    {
        byte[] track0 = BuildTrackPayload(
            (0, NoteOn(0, noteNumber, 80)),
            (480, NoteOff(0, noteNumber)));

        return BuildSmf(0, 480, track0);
    }

    public static byte[] BuildOutOfRangePitchMidi()
    {
        byte[] track0 = BuildTrackPayload(
            (0, TrackName("OutOfRangePitches")),
            (0, SetTempo(500_000)),
            (0, TimeSignature(4, 2)),
            (0, NoteOn(0, 12, 80)),
            (0, NoteOn(0, 60, 85)),
            (0, NoteOn(0, 120, 80)),
            (480, NoteOff(0, 12)),
            (0, NoteOff(0, 60)),
            (0, NoteOff(0, 120)),
            (1440, TrackName("EndPad")));

        return BuildSmf(0, 480, track0);
    }

    public static byte[] BuildTripletAndBarlineTieMidi()
    {
        // Bar 1 (0..1920): 3 eighth-triplets (160 ticks each) at ticks 0, 160, 320;
        // then at beat 4 (delta 960 -> tick 1440), G4 (67) held for 960 ticks across barline (1440..2400).
        // Bar 2 also has C3 (48) at tick 1920..2880 (and pad to bar 2 end at 3840).
        byte[] track0 = BuildTrackPayload(
            (0, TrackName("TripletAndBarlineTie")),
            (0, SetTempo(500_000)),
            (0, TimeSignature(4, 2)),
            (0, NoteOn(0, 60, 90)),
            (160, NoteOff(0, 60)),
            (0, NoteOn(0, 62, 90)),
            (160, NoteOff(0, 62)),
            (0, NoteOn(0, 64, 90)),
            (160, NoteOff(0, 64)),
            (960, NoteOn(0, 67, 95)),  // tick 1440
            (480, NoteOn(0, 48, 85)),  // tick 1920 (Bar 2 start)
            (480, NoteOff(0, 67)),     // tick 2400 (G4 ends in Bar 2)
            (480, NoteOff(0, 48)),     // tick 2880
            (960, TrackName("EndPad"))); // tick 3840

        return BuildSmf(0, 480, track0);
    }

    public static byte[] BuildExtremeKeySignatureAndLedgerMidi()
    {
        // Bar 1 (0..1920): -7 (Cb major) with A0 (21), C4 (60), C8 (108).
        // Bar 2 (1920..3840): +7 (C# major) with F#2 (42), C#4 (61), A#5 (82).
        byte[] track0 = BuildTrackPayload(
            (0, TrackName("ExtremeKeysAndLedgers")),
            (0, SetTempo(500_000)),
            (0, TimeSignature(4, 2)),
            (0, KeySignature(-7, false)),
            (0, NoteOn(0, 21, 90)),
            (0, NoteOn(0, 60, 90)),
            (0, NoteOn(0, 108, 90)),
            (960, NoteOff(0, 21)),
            (0, NoteOff(0, 60)),
            (0, NoteOff(0, 108)),
            (960, KeySignature(7, false)),
            (0, NoteOn(0, 42, 90)),
            (0, NoteOn(0, 61, 90)),
            (0, NoteOn(0, 82, 90)),
            (960, NoteOff(0, 42)),
            (0, NoteOff(0, 61)),
            (0, NoteOff(0, 82)),
            (960, TrackName("EndPad")));

        return BuildSmf(0, 480, track0);
    }

    public static byte[] BuildDenseChordBurstMidi(int noteCount = 80)
    {
        var trackEvents = new List<(long DeltaTicks, byte[] EventBytes)>
        {
            (0, TrackName("DenseChordBurst")),
            (0, SetTempo(500_000)),
            (0, TimeSignature(4, 2))
        };

        for (int i = 0; i < noteCount; i++)
        {
            int pitch = 24 + (i % 80); // 24..103, all within 88-key range
            trackEvents.Add((i == 0 ? 0 : 10, NoteOn(0, pitch, 95)));
        }

        trackEvents.Add((1120, NoteOff(0, 24)));
        for (int i = 1; i < noteCount; i++)
        {
            int pitch = 24 + (i % 80);
            trackEvents.Add((0, NoteOff(0, pitch)));
        }

        return BuildSmf(0, 480, BuildTrackPayload(trackEvents.ToArray()));
    }

    public static byte[] BuildDenseRepertoireMidi(int bars = 120, int notesPerBar = 24, int tracks = 2)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bars, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(notesPerBar, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(tracks, 1);

        const ushort ppqn = 480;
        var trackEvents = new List<(long Tick, int Order, byte[] Bytes)>[tracks];
        for (int t = 0; t < tracks; t++)
        {
            string name = tracks == 1
                ? "Piano"
                : t == 0
                    ? "Right Hand"
                    : t == 1
                        ? "Left Hand"
                        : $"Voice {t + 1}";
            trackEvents[t] = [(0L, 0, TrackName(name))];
        }

        int meterChange1Bar = Math.Max(1, bars / 3);
        int meterChange2Bar = Math.Max(meterChange1Bar + 1, (2 * bars) / 3);
        int orderCounter = 1;

        long barStartTick = 0L;
        for (int bar = 0; bar < bars; bar++)
        {
            long ticksPerBar;
            if (bar == 0)
            {
                trackEvents[0].Add((barStartTick, orderCounter++, SetTempo(500_000)));
                trackEvents[0].Add((barStartTick, orderCounter++, TimeSignature(4, 2)));
                trackEvents[0].Add((barStartTick, orderCounter++, KeySignature(0, false)));
                ticksPerBar = 4 * ppqn;
            }
            else if (bar == meterChange1Bar && bar < bars)
            {
                trackEvents[0].Add((barStartTick, orderCounter++, SetTempo(555_555)));
                trackEvents[0].Add((barStartTick, orderCounter++, TimeSignature(3, 2)));
                trackEvents[0].Add((barStartTick, orderCounter++, KeySignature(1, false)));
                ticksPerBar = 3 * ppqn;
            }
            else if (bar == meterChange2Bar && bar < bars)
            {
                trackEvents[0].Add((barStartTick, orderCounter++, SetTempo(454_545)));
                trackEvents[0].Add((barStartTick, orderCounter++, TimeSignature(6, 3)));
                trackEvents[0].Add((barStartTick, orderCounter++, KeySignature(-3, false)));
                ticksPerBar = 6 * (ppqn / 2);
            }
            else if (bar < meterChange1Bar)
            {
                ticksPerBar = 4 * ppqn;
            }
            else if (bar < meterChange2Bar)
            {
                ticksPerBar = 3 * ppqn;
            }
            else
            {
                ticksPerBar = 6 * (ppqn / 2);
            }

            int basePerTrack = notesPerBar / tracks;
            int remainder = notesPerBar % tracks;

            for (int t = 0; t < tracks; t++)
            {
                int countForTrack = basePerTrack + (t < remainder ? 1 : 0);
                if (countForTrack == 0)
                {
                    continue;
                }

                int channel = t < 9 ? t : (t + 1) % 16;
                if (channel == 9)
                {
                    channel = 0;
                }

                int slotCount = Math.Max(1, countForTrack / 2);
                long slotStep = Math.Max(40L, ticksPerBar / slotCount);
                for (int n = 0; n < countForTrack; n++)
                {
                    // Pair consecutive notes into overlapping 2-note chords every 2nd note
                    int slot = n / 2;
                    long noteStart = barStartTick + Math.Min(ticksPerBar - 40L, slot * slotStep);
                    bool isBarlineTieCandidate = t == 0 && n == countForTrack - 1 && bar < bars - 1 && (bar % 4 == 0);
                    long duration = isBarlineTieCandidate
                        ? (barStartTick + ticksPerBar - noteStart) + 180L
                        : Math.Max(30L, slotStep - 20L);
                    long noteEnd = noteStart + duration;

                    int pitch = isBarlineTieCandidate
                        ? 88
                        : tracks == 1
                            ? ((n % 2 == 0) ? 60 + ((bar + n) % 18) : 40 + ((bar + n) % 16))
                            : t == 0
                                ? 60 + (((bar * 3 + n * 2) + (n % 2) * 4) % 20)
                                : t == 1
                                    ? 36 + (((bar * 2 + n * 3) + (n % 2) * 4) % 22)
                                    : 48 + (((bar + n) * 2) % 24);

                    // Ensure distinct chord tone pitches inside the same slot
                    if (!isBarlineTieCandidate && n % 2 == 1)
                    {
                        pitch = Math.Min(87, pitch + 4);
                    }

                    trackEvents[t].Add((noteStart, orderCounter++, NoteOn(channel, pitch, 80 + ((bar + n) % 40))));
                    trackEvents[t].Add((noteEnd, orderCounter++, NoteOff(channel, pitch)));
                }
            }

            barStartTick += ticksPerBar;
        }

        byte[][] payloads = new byte[tracks][];
        for (int t = 0; t < tracks; t++)
        {
            List<(long Tick, int Order, byte[] Bytes)> events = trackEvents[t];
            events.Sort(static (a, b) =>
            {
                int cmp = a.Tick.CompareTo(b.Tick);
                return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
            });

            var deltaEvents = new (long DeltaTicks, byte[] EventBytes)[events.Count];
            long prevTick = 0L;
            for (int i = 0; i < events.Count; i++)
            {
                deltaEvents[i] = (events[i].Tick - prevTick, events[i].Bytes);
                prevTick = events[i].Tick;
            }

            payloads[t] = BuildTrackPayload(deltaEvents);
        }

        ushort format = (ushort)(tracks > 1 ? 1 : 0);
        return BuildSmf(format, ppqn, payloads);
    }

    public static byte[] BuildLargeSingleTrackMidi(int noteCount = 5000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(noteCount, 1);

        var trackEvents = new List<(long DeltaTicks, byte[] EventBytes)>(noteCount * 2 + 4)
        {
            (0, TrackName("LargeSingleTrack")),
            (0, SetTempo(500_000)),
            (0, TimeSignature(4, 2)),
            (0, KeySignature(0, false))
        };

        for (int i = 0; i < noteCount; i++)
        {
            int pitch = (i % 2 == 0)
                ? 60 + (i % 25) // Right-hand range C4..C6
                : 36 + (i % 24); // Left-hand range C2..B3
            int velocity = 75 + (i % 45);
            trackEvents.Add((i == 0 ? 0 : 10, NoteOn(0, pitch, velocity)));
            trackEvents.Add((110, NoteOff(0, pitch)));
        }

        return BuildSmf(0, 480, BuildTrackPayload(trackEvents.ToArray()));
    }

    private static void WriteHeaderChunk(Stream stream, ushort format, ushort trackCount, ushort division)
    {
        Span<byte> header = stackalloc byte[14];
        header[0] = (byte)'M';
        header[1] = (byte)'T';
        header[2] = (byte)'h';
        header[3] = (byte)'d';
        BinaryPrimitives.WriteUInt32BigEndian(header[4..8], 6);
        BinaryPrimitives.WriteUInt16BigEndian(header[8..10], format);
        BinaryPrimitives.WriteUInt16BigEndian(header[10..12], trackCount);
        BinaryPrimitives.WriteUInt16BigEndian(header[12..14], division);
        stream.Write(header);
    }

    private static void WriteTrackChunk(Stream stream, byte[] payload)
    {
        Span<byte> chunkHeader = stackalloc byte[8];
        chunkHeader[0] = (byte)'M';
        chunkHeader[1] = (byte)'T';
        chunkHeader[2] = (byte)'r';
        chunkHeader[3] = (byte)'k';
        BinaryPrimitives.WriteUInt32BigEndian(chunkHeader[4..8], (uint)payload.Length);
        stream.Write(chunkHeader);
        stream.Write(payload, 0, payload.Length);
    }

    private static void WriteVlq(Stream stream, long value)
    {
        ulong v = (ulong)Math.Max(0L, value);
        Span<byte> buffer = stackalloc byte[8];
        int count = 0;

        buffer[count++] = (byte)(v & 0x7F);
        v >>= 7;
        while (v > 0)
        {
            buffer[count++] = (byte)((v & 0x7F) | 0x80);
            v >>= 7;
        }

        for (int i = count - 1; i >= 0; i--)
        {
            stream.WriteByte(buffer[i]);
        }
    }
}
