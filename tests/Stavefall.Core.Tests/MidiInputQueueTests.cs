using Stavefall.Core.Midi;
using Xunit;

namespace Stavefall.Core.Tests;

public class MidiInputQueueTests
{
    [Fact]
    public void Enqueue_NoteOnWithZeroVelocity_NormalizesToNoteOffPreservingChannelNoteAndTimestamp()
    {
        var queue = new MidiInputQueue();
        var rawNoteOnZero = new MidiInputEvent(
            TimestampTicks: 987654321L,
            Status: 0x92,
            Data1: 60,
            Data2: 0,
            Kind: MidiEventKind.NoteOn);

        queue.Enqueue(rawNoteOnZero);

        Assert.True(queue.TryDequeue(out MidiInputEvent dequeued));
        Assert.Equal(MidiEventKind.NoteOff, dequeued.Kind);
        Assert.Equal((byte)0x82, dequeued.Status);
        Assert.Equal(2, dequeued.Channel);
        Assert.Equal(60, dequeued.NoteNumber);
        Assert.Equal(0, dequeued.Velocity);
        Assert.Equal(987654321L, dequeued.TimestampTicks);
        Assert.True(dequeued.IsNoteOff);
        Assert.False(dequeued.IsNoteOn);
    }

    [Theory]
    [InlineData(MidiEventKind.Sustain, 63, false)]
    [InlineData(MidiEventKind.Sustain, 64, true)]
    [InlineData(MidiEventKind.Sustain, 127, true)]
    [InlineData(MidiEventKind.Sustain, 0, false)]
    [InlineData(MidiEventKind.ControlChange, 63, false)]
    [InlineData(MidiEventKind.ControlChange, 64, true)]
    [InlineData(MidiEventKind.ControlChange, 127, true)]
    [InlineData(MidiEventKind.ControlChange, 0, false)]
    public void Enqueue_SustainAndCc64_TrackSustainBoundaryAt64(MidiEventKind kind, byte value, bool expectedPressed)
    {
        var queue = new MidiInputQueue();
        var evt = new MidiInputEvent(100, 0xB0, MidiInputEvent.SustainControllerNumber, value, kind);

        queue.Enqueue(evt);

        Assert.Equal(expectedPressed, queue.IsSustainPressed);
    }

    [Fact]
    public void Enqueue_NonSustainControlChange_DoesNotChangeSustainState()
    {
        var queue = new MidiInputQueue();
        queue.Enqueue(new MidiInputEvent(10, 0xB0, 64, 127, MidiEventKind.Sustain));
        Assert.True(queue.IsSustainPressed);

        // CC 1 (modulation wheel) with value 0 must not clear sustain state.
        queue.Enqueue(new MidiInputEvent(20, 0xB0, 1, 0, MidiEventKind.ControlChange));
        Assert.True(queue.IsSustainPressed);
    }

    [Fact]
    public void TryFromRawMessage_FiltersSystemRealTimeAndParsesNoteAndCcMessages()
    {
        // Active Sensing (0xFE) and MIDI Clock (0xF8) must be filtered out.
        Assert.False(MidiInputEvent.TryFromRawMessage(100, 0x000000FEu, out _));
        Assert.False(MidiInputEvent.TryFromRawMessage(100, 0x000000F8u, out _));
        Assert.False(MidiInputEvent.TryFromRawMessage(100, 0x000000F0u, out _));
        Assert.False(MidiInputEvent.TryFromRawMessage(100, 0x00000040u, out _));

        // Note On ch 0, note 60, vel 100
        Assert.True(MidiInputEvent.TryFromRawMessage(200, 0x00643C90u, out MidiInputEvent noteOn));
        Assert.Equal(MidiEventKind.NoteOn, noteOn.Kind);
        Assert.Equal(60, noteOn.NoteNumber);
        Assert.Equal(100, noteOn.Velocity);

        // Note On ch 1, note 64, vel 0 -> NoteOff
        Assert.True(MidiInputEvent.TryFromRawMessage(300, 0x00004091u, out MidiInputEvent noteOffZero));
        Assert.Equal(MidiEventKind.NoteOff, noteOffZero.Kind);
        Assert.Equal(1, noteOffZero.Channel);
        Assert.Equal(64, noteOffZero.NoteNumber);

        // CC 64 pressed (value 127)
        Assert.True(MidiInputEvent.TryFromRawMessage(400, 0x007F40B0u, out MidiInputEvent sustain));
        Assert.Equal(MidiEventKind.Sustain, sustain.Kind);
        Assert.True(sustain.IsSustain);
        Assert.True(sustain.IsSustainPressed);
    }

    [Fact]
    public void DrainTo_ReusesCallerListAndRespectsMaxEvents()
    {
        var queue = new MidiInputQueue();
        for (byte i = 0; i < 5; i++)
        {
            queue.Enqueue(new MidiInputEvent(i, 0x90, (byte)(60 + i), 80, MidiEventKind.NoteOn));
        }

        var buffer = new List<MidiInputEvent>(8);
        int firstBatch = queue.DrainTo(buffer, maxEvents: 3);

        Assert.Equal(3, firstBatch);
        Assert.Equal(3, buffer.Count);
        Assert.Equal(60, buffer[0].NoteNumber);
        Assert.Equal(62, buffer[2].NoteNumber);
        Assert.Equal(2, queue.Count);

        buffer.Clear();
        int secondBatch = queue.DrainTo(buffer);
        Assert.Equal(2, secondBatch);
        Assert.Equal(63, buffer[0].NoteNumber);
        Assert.Equal(64, buffer[1].NoteNumber);
        Assert.True(queue.IsEmpty);
    }

    [Fact]
    public void Enqueue_ExceedingCapacity_DropsOldestAndIncrementsDroppedCount()
    {
        var queue = new MidiInputQueue(maxCapacity: 3);

        for (byte i = 0; i < 5; i++)
        {
            queue.Enqueue(new MidiInputEvent(i, 0x90, (byte)(60 + i), 90, MidiEventKind.NoteOn));
        }

        Assert.Equal(3, queue.Count);
        Assert.Equal(2, queue.DroppedCount);

        var drained = new List<MidiInputEvent>();
        queue.DrainTo(drained);
        Assert.Equal([62, 63, 64], drained.Select(static e => e.NoteNumber).ToArray());
    }

    [Fact]
    public void Clear_ResetsSustainStateByDefaultAndCanPreserveWhenRequested()
    {
        var queue = new MidiInputQueue();
        Assert.Equal(0L, queue.ResetSequence);
        queue.Enqueue(new MidiInputEvent(1, 0xB0, 64, 100, MidiEventKind.Sustain));
        queue.Enqueue(new MidiInputEvent(2, 0x90, 60, 80, MidiEventKind.NoteOn));

        queue.Clear(resetSustainState: false);
        Assert.True(queue.IsEmpty);
        Assert.True(queue.IsSustainPressed);
        Assert.Equal(1L, queue.ResetSequence);

        queue.Enqueue(new MidiInputEvent(3, 0x90, 62, 80, MidiEventKind.NoteOn));
        queue.Clear(resetSustainState: true);
        Assert.True(queue.IsEmpty);
        Assert.False(queue.IsSustainPressed);
        Assert.Equal(2L, queue.ResetSequence);
    }

    [Fact]
    public void Constructor_InvalidCapacity_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MidiInputQueue(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MidiInputQueue(-10));
    }

    [Fact]
    public async Task ConcurrentProducersAndConsumer_PreserveAllEventsWithinCapacity()
    {
        const int producerCount = 4;
        const int eventsPerProducer = 250;
        var queue = new MidiInputQueue(maxCapacity: 2048);

        var producers = Enumerable.Range(0, producerCount)
            .Select(p => Task.Run(() =>
            {
                for (int i = 0; i < eventsPerProducer; i++)
                {
                    queue.Enqueue(new MidiInputEvent(
                        TimestampTicks: p * 1000L + i,
                        Status: 0x90,
                        Data1: (byte)(40 + (i % 48)),
                        Data2: 80,
                        Kind: MidiEventKind.NoteOn));
                }
            }))
            .ToArray();

        await Task.WhenAll(producers);

        var drained = new List<MidiInputEvent>(producerCount * eventsPerProducer);
        queue.DrainTo(drained);

        Assert.Equal(producerCount * eventsPerProducer, drained.Count);
        Assert.Equal(0, queue.DroppedCount);
    }

    [Fact]
    public async Task ConcurrentProducersUnderOverflow_MaintainExactDropAccountingAndBoundedCount()
    {
        const int producerCount = 4;
        const int eventsPerProducer = 2000;
        const int maxCapacity = 64;
        var queue = new MidiInputQueue(maxCapacity: maxCapacity);
        var drained = new List<MidiInputEvent>(producerCount * eventsPerProducer);
        using var producersDone = new ManualResetEventSlim(false);

        Task consumer = Task.Run(() =>
        {
            var local = new List<MidiInputEvent>(64);
            while (!producersDone.IsSet || !queue.IsEmpty)
            {
                local.Clear();
                if (queue.DrainTo(local, maxEvents: 32) > 0)
                {
                    drained.AddRange(local);
                }
                else
                {
                    Thread.Yield();
                }
            }
        });

        Task[] producers = Enumerable.Range(0, producerCount)
            .Select(p => Task.Run(() =>
            {
                for (int i = 0; i < eventsPerProducer; i++)
                {
                    queue.Enqueue(new MidiInputEvent(
                        TimestampTicks: p * 10000L + i,
                        Status: 0x90,
                        Data1: (byte)(40 + (i % 48)),
                        Data2: 80,
                        Kind: MidiEventKind.NoteOn));
                }
            }))
            .ToArray();

        await Task.WhenAll(producers);
        Assert.True(queue.Count <= maxCapacity);
        producersDone.Set();
        await consumer;

        Assert.Equal(producerCount * eventsPerProducer, drained.Count + queue.DroppedCount + queue.Count);
    }

    [Fact]
    public void DrainTo_WithAtomicState_CapturesResetSequenceAndSustainConsistentWithEvents()
    {
        var queue = new MidiInputQueue();
        var buffer = new List<MidiInputEvent>(16);

        queue.Enqueue(new MidiInputEvent(10, 0xB0, 64, 127, MidiEventKind.Sustain));
        queue.Enqueue(new MidiInputEvent(11, 0x90, 48, 90, MidiEventKind.NoteOn));
        queue.Clear(resetSustainState: true);
        queue.Enqueue(new MidiInputEvent(12, 0x90, 60, 100, MidiEventKind.NoteOn));

        int drained = queue.DrainTo(buffer, out long resetSequence, out bool isSustainPressed);

        Assert.Equal(1, drained);
        Assert.Single(buffer);
        Assert.Equal(60, buffer[0].NoteNumber);
        Assert.Equal(1L, resetSequence);
        Assert.False(isSustainPressed);

        buffer.Clear();
        queue.Enqueue(new MidiInputEvent(13, 0xB0, 64, 127, MidiEventKind.Sustain));
        queue.Clear(resetSustainState: false);
        int drainedAfterPreserve = queue.DrainTo(buffer, out long resetSeq2, out bool sustainPreserved);

        Assert.Equal(0, drainedAfterPreserve);
        Assert.Empty(buffer);
        Assert.Equal(2L, resetSeq2);
        Assert.True(sustainPreserved);
    }

    [Fact]
    public void EnqueueClearDrainTo_SteadyState_AllocatesZeroBytes()
    {
        var queue = new MidiInputQueue();
        var buffer = new List<MidiInputEvent>(64);

        // Warm up JIT
        queue.Enqueue(new MidiInputEvent(1, 0x90, 60, 90, MidiEventKind.NoteOn));
        queue.Clear(resetSustainState: true);
        queue.Enqueue(new MidiInputEvent(2, 0x90, 64, 90, MidiEventKind.NoteOn));
        queue.DrainTo(buffer, out _, out _);
        buffer.Clear();

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            queue.Enqueue(new MidiInputEvent(10 + i, 0x90, 48, 90, MidiEventKind.NoteOn));
            queue.Clear(resetSustainState: true);
            queue.Enqueue(new MidiInputEvent(20 + i, 0x90, 60, 90, MidiEventKind.NoteOn));
            queue.DrainTo(buffer, out _, out _);
            buffer.Clear();
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0L, allocAfter - allocBefore);
    }
}
