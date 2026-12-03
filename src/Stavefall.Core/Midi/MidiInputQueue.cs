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
    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _count;
            }
        }
    }
    /// <summary>Gets a value indicating whether the queue is currently empty.</summary>
    public bool IsEmpty
    {
        get
        {
            lock (_sync)
            {
                return _count == 0;
            }
        }
    }
    /// <summary>Gets a value indicating whether the sustain pedal (CC 64) is currently pressed (&gt;= 64).</summary>
    public bool IsSustainPressed
    {
        get
        {
            lock (_sync)
            {
                return _isSustainPressed;
            }
        }
    }
    /// <summary>Gets the latest CC 64 sustain pedal value (0–127) tracked by the queue.</summary>
    public int SustainPedalValue
    {
        get
        {
            lock (_sync)
            {
                return _sustainPedalValue;
            }
        }
    }
    /// <summary>Gets a value indicating whether the sustain pedal is currently in the half-pedal range (1–63).</summary>
    public bool IsHalfPedalActive
    {
        get
        {
            lock (_sync)
            {
                return _sustainPedalValue is > 0 and < 64;
            }
        }
    }
    /// <summary>Gets the total number of oldest events dropped due to queue capacity overflow.</summary>
    public long DroppedCount
    {
        get
        {
            lock (_sync)
            {
                return _droppedCount;
            }
        }
    }
    /// <summary>Gets a monotonically increasing sequence number incremented whenever <see cref="Clear"/> resets the queue.</summary>
    public long ResetSequence
    {
        get
        {
            lock (_sync)
            {
                return _resetSequence;
            }
        }
    }

    /// <summary>Normalizes and enqueues a MIDI input event, updating sustain state if CC 64 is received.</summary>
    public void Enqueue(MidiInputEvent midiEvent)
    {
        MidiInputEvent normalized = midiEvent.Normalize();
        lock (_sync)
        {
            if (normalized.IsSustain)
            {
                _isSustainPressed = normalized.IsSustainPressed;
                _sustainPedalValue = normalized.ControllerValue;
            }
            if (_count == _maxCapacity)
            {
                if (++_head == _buffer.Length)
                {
                    _head = 0;
                }
                _count--;
                _droppedCount++;
            }
            else if (_count == _buffer.Length)
            {
                GrowBufferLocked();
            }

            int tail = _head + _count;
            if (tail >= _buffer.Length)
            {
                tail -= _buffer.Length;
            }
            _buffer[tail] = normalized;
            _count++;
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
            if (++_head == _buffer.Length)
            {
                _head = 0;
            }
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
            resetSequence = _resetSequence;
            isSustainPressed = _isSustainPressed;
            sustainPedalValue = _sustainPedalValue;
            return toDrain;
        }
    }

    /// <summary>Clears all queued events and optionally resets the tracked sustain pedal state.</summary>
    public void Clear(bool resetSustainState = true)
    {
        lock (_sync)
        {
            _head = 0;
            _count = 0;
            if (_buffer.Length > DefaultMaxCapacity && _maxCapacity > DefaultMaxCapacity)
            {
                _buffer = new MidiInputEvent[DefaultMaxCapacity];
            }
            if (resetSustainState)
            {
                _isSustainPressed = false;
                _sustainPedalValue = 0;
            }
            _resetSequence++;
        }
    }

    private void GrowBufferLocked()
    {
        var grown = new MidiInputEvent[(int)Math.Min((long)_buffer.Length * 2, _maxCapacity)];
        int firstPart = _buffer.Length - _head;
        Array.Copy(_buffer, _head, grown, 0, firstPart);
        if (_head > 0)
        {
            Array.Copy(_buffer, 0, grown, firstPart, _head);
        }
        _buffer = grown;
        _head = 0;
    }
}
