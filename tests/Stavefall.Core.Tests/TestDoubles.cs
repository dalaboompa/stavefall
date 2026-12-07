using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Xunit;

namespace Stavefall.Core.Tests;

[CollectionDefinition("WinMmSerialHardware", DisableParallelization = true)]
public sealed class WinMmSerialHardwareCollectionDefinition;

internal sealed class FakePracticeClock : IPracticeClock
{
    public const long TicksPerMillisecond = 10_000;

    public long NowTicks
    {
        get; set;
    }

    public void AdvanceMs(double milliseconds)
        => NowTicks += MillisecondsToTicks(milliseconds);

    public double TicksToMilliseconds(long deltaTicks)
        => (double)deltaTicks / TicksPerMillisecond;

    public long MillisecondsToTicks(double milliseconds)
    {
        if (!double.IsFinite(milliseconds))
        {
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
        }

        return (long)Math.Round(milliseconds * TicksPerMillisecond, MidpointRounding.AwayFromZero);
    }
}

internal sealed class FakeMidiInput : IMidiInput
{
    public event Action<MidiInputEvent>? MessageReceived;
    public event Action<MidiConnectionState, string?>? StateChanged;

    public List<MidiDeviceInfo> Devices { get; } = [];
    public bool NextOpenPortBusy
    {
        get; set;
    }
    public string? NextOpenError
    {
        get; set;
    }
    public int OpenCallCount
    {
        get; private set;
    }
    public int CloseCallCount
    {
        get; private set;
    }
    public int OpenHandleBalance
    {
        get; private set;
    }
    public bool IsDisposed
    {
        get; private set;
    }

    public MidiConnectionState State { get; private set; } = MidiConnectionState.Disconnected;
    public MidiDeviceInfo? CurrentDevice
    {
        get; private set;
    }

    public IReadOnlyList<MidiDeviceInfo> GetDevices() => Devices.ToArray();

    public bool Open(int deviceIndex, out string? errorMessage)
    {
        OpenCallCount++;
        MidiDeviceInfo? target = Devices.FirstOrDefault(d => d.DeviceIndex == deviceIndex);
        if (target is null)
        {
            errorMessage = $"Device {deviceIndex} not found.";
            State = MidiConnectionState.Error;
            CurrentDevice = null;
            StateChanged?.Invoke(State, errorMessage);
            return false;
        }

        if (NextOpenPortBusy)
        {
            errorMessage = $"MIDI input device '{target.Name}' is already in use by another application.";
            State = MidiConnectionState.PortBusy;
            CurrentDevice = target;
            StateChanged?.Invoke(State, errorMessage);
            return false;
        }

        if (!string.IsNullOrWhiteSpace(NextOpenError))
        {
            errorMessage = NextOpenError;
            State = MidiConnectionState.Error;
            CurrentDevice = null;
            StateChanged?.Invoke(State, errorMessage);
            return false;
        }

        if (OpenHandleBalance == 0)
        {
            OpenHandleBalance++;
        }

        CurrentDevice = target;
        State = MidiConnectionState.Connected;
        errorMessage = null;
        StateChanged?.Invoke(State, null);
        return true;
    }

    public void Emit(MidiInputEvent midiEvent) => MessageReceived?.Invoke(midiEvent);

    public void Close()
    {
        CloseCallCount++;
        if (OpenHandleBalance > 0)
        {
            OpenHandleBalance--;
        }

        bool changed = State != MidiConnectionState.Disconnected || CurrentDevice is not null;
        State = MidiConnectionState.Disconnected;
        CurrentDevice = null;
        if (changed)
        {
            StateChanged?.Invoke(State, null);
        }
    }

    public void Dispose()
    {
        Close();
        IsDisposed = true;
    }
}

internal sealed class FakeMidiOutput : IMidiOutput
{
    public List<MidiDeviceInfo> Devices { get; } = [];
    public List<(string Kind, int Channel, int Data1, int Data2)> SentMessages { get; } = [];
    public int SendAllNotesOffCount
    {
        get; private set;
    }
    public bool NextOpenPortBusy
    {
        get; set;
    }
    public int OpenCallCount
    {
        get; private set;
    }
    public int CloseCallCount
    {
        get; private set;
    }
    public int OpenHandleBalance
    {
        get; private set;
    }
    public bool IsDisposed
    {
        get; private set;
    }

    public MidiConnectionState State { get; private set; } = MidiConnectionState.Disconnected;
    public MidiDeviceInfo? CurrentDevice
    {
        get; private set;
    }

    public IReadOnlyList<MidiDeviceInfo> GetDevices() => Devices.ToArray();

    public bool Open(int deviceIndex, out string? errorMessage)
    {
        OpenCallCount++;
        MidiDeviceInfo? target = Devices.FirstOrDefault(d => d.DeviceIndex == deviceIndex);
        if (target is null)
        {
            errorMessage = $"Output device {deviceIndex} not found.";
            State = MidiConnectionState.Error;
            CurrentDevice = null;
            return false;
        }

        if (NextOpenPortBusy)
        {
            errorMessage = $"MIDI output device '{target.Name}' is already in use by another application.";
            State = MidiConnectionState.PortBusy;
            CurrentDevice = target;
            return false;
        }

        if (OpenHandleBalance == 0)
        {
            OpenHandleBalance++;
        }

        CurrentDevice = target;
        State = MidiConnectionState.Connected;
        errorMessage = null;
        return true;
    }

    public void SendNoteOn(int channel, int note, int velocity)
        => SentMessages.Add(("NoteOn", channel, note, velocity));

    public void SendNoteOff(int channel, int note)
        => SentMessages.Add(("NoteOff", channel, note, 0));

    public void SendControlChange(int channel, int controller, int value)
        => SentMessages.Add(("CC", channel, controller, value));

    public void SendAllNotesOff() => SendAllNotesOffCount++;

    public void Close()
    {
        CloseCallCount++;
        if (OpenHandleBalance > 0)
        {
            OpenHandleBalance--;
        }

        State = MidiConnectionState.Disconnected;
        CurrentDevice = null;
    }

    public void Dispose()
    {
        Close();
        IsDisposed = true;
    }
}

/// <summary>Settings helpers shared by UI tests.</summary>
internal static class TestSettings
{
    /// <summary>
    /// Seeds PlayAlong mode with every Practice toolbar option visible. UI tests that check layout, hit-testing and
    /// automation of all controls use this; fresh-user defaults (Wait mode, options collapsed) have their own tests.
    /// </summary>
    public static void UseFullToolbarPlayAlong(SettingsStore store)
        => store.Save(store.Load() with
        {
            PracticeMode = PracticeMode.PlayAlong,
            ShowAllPracticeControls = true
        });
}
