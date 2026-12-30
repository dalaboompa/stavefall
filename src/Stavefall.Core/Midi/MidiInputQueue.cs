using System.Diagnostics.CodeAnalysis;

namespace Stavefall.Core.Midi;

/// <summary>Thread-safe, bounded zero-allocation queue bridging MIDI input callbacks and the practice engine.</summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "MidiInputQueue is an established public ring-buffer queue API consumed across Core, Midi, App, and test assemblies.")]
public sealed class MidiInputQueue
{
    /// <summary>Default maximum number of buffered events before oldest entries are dropped.</summary>
    public const int DefaultMaxCapacity = 4096;

    private readonly Lock _sync = new();
    private readonly int _maxCapacity;
    private MidiInputEvent[] _buffer;
    private int _head, _count, _sustainPedalValue;
    private bool _isSustainPressed;
    private long _droppedCount, _resetSequence;

    /// <summary>Initializes a new instance of <see cref="MidiInputQueue"/>.</summary>
    public MidiInputQueue(int maxCapacity = DefaultMaxCapacity)
    {
        if (maxCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCapacity), "Queue capacity must be positive.");
        }
        _maxCapacity = maxCapacity;
        _buffer = new MidiInputEvent[Math.Min(maxCapacity, DefaultMaxCapacity)];
    }

    /// <summary>Gets the number of events currently queued.</summary>
    public int Count => ReadLocked(static q => q._count);
    /// <summary>Gets a value indicating whether the queue is currently empty.</summary>
    public bool IsEmpty => ReadLocked(static q => q._count == 0);
    /// <summary>Gets a value indicating whether the sustain pedal (CC 64) is currently pressed (&gt;= 64).</summary>
    public bool IsSustainPressed => ReadLocked(static q => q._isSustainPressed);
    /// <summary>Gets the latest CC 64 sustain pedal value (0–127) tracked by the queue.</summary>
    public int SustainPedalValue => ReadLocked(static q => q._sustainPedalValue);
    /// <summary>Gets a value indicating whether the sustain pedal is currently in the half-pedal range (1–63).</summary>
    public bool IsHalfPedalActive => ReadLocked(static q => q._sustainPedalValue is > 0 and < 64);
    /// <summary>Gets the total number of oldest events dropped due to queue capacity overflow.</summary>
    public long DroppedCount => ReadLocked(static q => q._droppedCount);
    /// <summary>Gets a monotonically increasing sequence number incremented whenever <see cref="Clear"/> resets the queue.</summary>
    public long ResetSequence => ReadLocked(static q => q._resetSequence);

    /// <summary>Normalizes and enqueues a MIDI input event, coalescing redundant CC 64 updates and protecting Note Off events on overflow.</summary>
    public void Enqueue(MidiInputEvent midiEvent)
    {
        MidiInputEvent normalized = midiEvent.Normalize();
        lock (_sync)
        {
            if (normalized.IsSustain)
            {
                (_isSustainPressed, _sustainPedalValue) = (normalized.IsSustainPressed, normalized.ControllerValue);

                // Coalesce consecutive same-zone CC 64 updates on the same channel so continuous half-pedal
                // streams never flood the ring buffer, while preserving press/release edge transitions.
                if (_count > 0)
                {
                    int tailIdx = (_head + _count - 1) % _buffer.Length;
                    MidiInputEvent tail = _buffer[tailIdx];
                    if (tail.IsSustain && tail.Channel == normalized.Channel
                        && (tail.ControllerValue == normalized.ControllerValue
                            || GetSustainZone(tail.ControllerValue) == GetSustainZone(normalized.ControllerValue)))
                    {
                        _buffer[tailIdx] = normalized;
                        return;
                    }
                }
            }

            if (_count == _maxCapacity)
            {
                if (!TryEvictOneForOverflowLocked(normalized))
                {
                    return;
                }
            }
            else if (_count == _buffer.Length)
            {
                var grown = new MidiInputEvent[(int)Math.Min((long)_buffer.Length * 2, _maxCapacity)];
                int firstPart = _buffer.Length - _head;
                Array.Copy(_buffer, _head, grown, 0, firstPart);
                if (_head > 0)
                {
                    Array.Copy(_buffer, 0, grown, firstPart, _head);
                }
                (_buffer, _head) = (grown, 0);
            }
            _buffer[(_head + _count++) % _buffer.Length] = normalized;
        }
    }

    /// <summary>Attempts to dequeue the oldest queued MIDI event.</summary>
    public bool TryDequeue(out MidiInputEvent midiEvent)
    {
        lock (_sync)
        {
            if (_count == 0)
            {
                midiEvent = default;
                return false;
            }
            midiEvent = _buffer[_head];
            _head = (_head + 1) % _buffer.Length;
            _count--;
            return true;
        }
    }

    /// <summary>Appends up to <paramref name="maxEvents"/> queued events into a caller-owned buffer without allocations.</summary>
    public int DrainTo(List<MidiInputEvent> destination, int maxEvents = int.MaxValue) => DrainTo(destination, out _, out _, out _, maxEvents);

    /// <summary>Atomically drains up to <paramref name="maxEvents"/> queued events while capturing reset sequence and sustain state.</summary>
    public int DrainTo(List<MidiInputEvent> destination, out long resetSequence, out bool isSustainPressed, int maxEvents = int.MaxValue)
        => DrainTo(destination, out resetSequence, out isSustainPressed, out _, maxEvents);

    /// <summary>Atomically drains up to <paramref name="maxEvents"/> queued events while capturing reset sequence and sustain depth.</summary>
    public int DrainTo(List<MidiInputEvent> destination, out long resetSequence, out bool isSustainPressed, out int sustainPedalValue, int maxEvents = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (maxEvents < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEvents), "Maximum drain count cannot be negative.");
        }
        lock (_sync)
        {
            int toDrain = Math.Min(maxEvents, _count);
            for (int i = 0; i < toDrain; i++)
            {
                destination.Add(_buffer[_head]);
                if (++_head == _buffer.Length)
                {
                    _head = 0;
                }
            }
            _count -= toDrain;
            (resetSequence, isSustainPressed, sustainPedalValue) = (_resetSequence, _isSustainPressed, _sustainPedalValue);
            return toDrain;
        }
    }

    /// <summary>Clears all queued events and optionally resets the tracked sustain pedal state.</summary>
    public void Clear(bool resetSustainState = true)
    {
        lock (_sync)
        {
            _head = _count = 0;
            if (_buffer.Length > DefaultMaxCapacity && _maxCapacity > DefaultMaxCapacity)
            {
                _buffer = new MidiInputEvent[DefaultMaxCapacity];
            }
            if (resetSustainState)
            {
                (_isSustainPressed, _sustainPedalValue) = (false, 0);
            }
            _resetSequence++;
        }
    }

    private static int GetSustainZone(int controllerValue) => controllerValue <= 0 ? 0 : controllerValue < 64 ? 1 : 2;

    private bool TryEvictOneForOverflowLocked(MidiInputEvent incoming)
    {
        int len = _buffer.Length;
        bool incomingIsCcOrSustain = incoming.IsSustain || incoming.Kind == MidiEventKind.ControlChange;

        // Prefer evicting an older Sustain/ControlChange entry before ever evicting a NoteOff (or NoteOn when incoming is CC/Sustain).
        if (incomingIsCcOrSustain || _buffer[_head].IsNoteOff)
        {
            int victimOffset = -1;
            for (int offset = 0; offset < _count; offset++)
            {
                MidiInputEvent candidate = _buffer[(_head + offset) % len];
                if (candidate.IsSustain || candidate.Kind == MidiEventKind.ControlChange)
                {
                    victimOffset = offset;
                    break;
                }
            }

            if (victimOffset >= 0)
            {
                RemoveAtOffsetLocked(victimOffset);
                _droppedCount++;
                return true;
            }

            // No CC/Sustain entries exist to evict. Never evict a NoteOff for an incoming Sustain/CC;
            // Sustain state fields were already updated above so current pedal depth remains accurate.
            if (incomingIsCcOrSustain)
            {
                for (int offset = 0; offset < _count; offset++)
                {
                    if (!_buffer[(_head + offset) % len].IsNoteOff)
                    {
                        RemoveAtOffsetLocked(offset);
                        _droppedCount++;
                        return true;
                    }
                }
                _droppedCount++;
                return false;
            }

            // Incoming is a note and head is a NoteOff: evict oldest non-NoteOff note if one exists.
            for (int offset = 1; offset < _count; offset++)
            {
                if (!_buffer[(_head + offset) % len].IsNoteOff)
                {
                    RemoveAtOffsetLocked(offset);
                    _droppedCount++;
                    return true;
                }
            }
        }

        _head = (_head + 1) % len;
        _count--;
        _droppedCount++;
        return true;
    }

    private void RemoveAtOffsetLocked(int offset)
    {
        int len = _buffer.Length;
        if (offset == 0)
        {
            _head = (_head + 1) % len;
            _count--;
            return;
        }
        for (int i = offset; i < _count - 1; i++)
        {
            _buffer[(_head + i) % len] = _buffer[(_head + i + 1) % len];
        }
        _count--;
    }

    private T ReadLocked<T>(Func<MidiInputQueue, T> getter)
    {
        lock (_sync)
        {
            return getter(this);
        }
    }
}
