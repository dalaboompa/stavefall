using System.Reflection;
using System.Runtime.InteropServices;
using Stavefall.Core.Midi;
using Stavefall.Midi;
using Stavefall.Midi.Devices;
using Stavefall.Midi.Interop;
using Xunit;

namespace Stavefall.Core.Tests;

public class WinMmSmokeTests
{
    [Fact]
    public void WinMmCapabilityStructs_MatchExactNativeSizes()
    {
        Assert.Equal(76, Marshal.SizeOf<WinMmInterop.MIDIINCAPSW>());
        Assert.Equal(84, Marshal.SizeOf<WinMmInterop.MIDIOUTCAPSW>());
    }

    [Fact]
    public void WinMmDevices_EnumerateWithoutThrowingAndExerciseGsSynthIfPresent()
    {
        using var midiInput = new WinMmMidiInput();
        using var midiOutput = new WinMmMidiOutput();

        IReadOnlyList<MidiDeviceInfo> inputs = midiInput.GetDevices();
        IReadOnlyList<MidiDeviceInfo> outputs = midiOutput.GetDevices();

        Assert.NotNull(inputs);
        Assert.NotNull(outputs);

        MidiDeviceInfo? gsSynth = outputs.FirstOrDefault(
            static d => d.Name.Contains("Microsoft GS Wavetable Synth", StringComparison.OrdinalIgnoreCase));

        if (gsSynth is not null)
        {
            bool opened = midiOutput.Open(gsSynth.DeviceIndex, out string? error);
            if (opened)
            {
                Assert.Null(error);
                Assert.Equal(MidiConnectionState.Connected, midiOutput.State);
                midiOutput.SendNoteOn(0, 60, 0);
                midiOutput.SendNoteOff(0, 60);
                midiOutput.SendControlChange(0, 64, 0);
                midiOutput.SendAllNotesOff();
                midiOutput.Close();
                Assert.Equal(MidiConnectionState.Disconnected, midiOutput.State);
            }
            else
            {
                // PortBusy or driver unavailable must still produce a clear error without throwing.
                Assert.False(string.IsNullOrWhiteSpace(error));
            }
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(9999)]
    public void WinMmInputAndOutput_InvalidDeviceIndex_ReturnFalseWithoutThrowing(int invalidIndex)
    {
        using var midiInput = new WinMmMidiInput();
        using var midiOutput = new WinMmMidiOutput();

        Assert.False(midiInput.Open(invalidIndex, out string? inError));
        Assert.False(string.IsNullOrWhiteSpace(inError));
        Assert.Equal(MidiConnectionState.Error, midiInput.State);

        Assert.False(midiOutput.Open(invalidIndex, out string? outError));
        Assert.False(string.IsNullOrWhiteSpace(outError));
        Assert.Equal(MidiConnectionState.Error, midiOutput.State);
    }

    [Fact]
    public void WinMmMidiInput_TryParseShortMessage_NormalizesAndFiltersSystemRealTime()
    {
        // Note On: status 0x90, note 60 (0x3C), vel 100 (0x64)
        Assert.True(WinMmMidiInput.TryParseShortMessage(0x00643C90u, 1234L, out MidiInputEvent noteOn));
        Assert.Equal(MidiEventKind.NoteOn, noteOn.Kind);
        Assert.Equal(60, noteOn.NoteNumber);
        Assert.Equal(100, noteOn.Velocity);
        Assert.Equal(1234L, noteOn.TimestampTicks);

        // Note On vel 0 -> NoteOff
        Assert.True(WinMmMidiInput.TryParseShortMessage(0x00003C90u, 1235L, out MidiInputEvent noteOffZero));
        Assert.Equal(MidiEventKind.NoteOff, noteOffZero.Kind);
        Assert.Equal(60, noteOffZero.NoteNumber);

        // CC 64 pressed
        Assert.True(WinMmMidiInput.TryParseShortMessage(0x007F40B0u, 1236L, out MidiInputEvent sustain));
        Assert.Equal(MidiEventKind.Sustain, sustain.Kind);
        Assert.True(sustain.IsSustainPressed);

        // Active Sensing 0xFE and MIDI Clock 0xF8 filtered
        Assert.False(WinMmMidiInput.TryParseShortMessage(0x000000FEu, 1237L, out _));
        Assert.False(WinMmMidiInput.TryParseShortMessage(0x000000F8u, 1238L, out _));
    }

    [Fact]
    public void WinMmMidiOutput_PackShortMessage_Packs7BitDataBytesCorrectly()
    {
        uint packed = WinMmMidiOutput.PackShortMessage(0x90, 0x3C, 0x64);
        Assert.Equal(0x00643C90u, packed);

        uint masked = WinMmMidiOutput.PackShortMessage(0xB0, 0xFF, 0x80);
        Assert.Equal(0x00007FB0u, masked);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(9999)]
    public void WinMmMidiOutput_FailedOpenWhileConnected_ClosesHandleAndResetsCurrentDevice(int invalidIndex)
    {
        FieldInfo handleField = typeof(WinMmMidiOutput).GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // 1. Deterministic hardware-independent verification: failed Open while connected must close/clear handle and reset device.
        using (var simulatedOutput = new WinMmMidiOutput())
        {
            var fakeDevice = new MidiDeviceInfo(0, "Simulated Synth", false);
            simulatedOutput.SetSimulatedOpenHandleForTest((IntPtr)0x1234, fakeDevice);
            Assert.NotEqual(IntPtr.Zero, (IntPtr)handleField.GetValue(simulatedOutput)!);
            Assert.Equal(MidiConnectionState.Connected, simulatedOutput.State);
            Assert.Equal(fakeDevice, simulatedOutput.CurrentDevice);

            bool reopenedInvalid = simulatedOutput.Open(invalidIndex, out string? simError);

            Assert.False(reopenedInvalid);
            Assert.False(string.IsNullOrWhiteSpace(simError));
            Assert.Equal(MidiConnectionState.Error, simulatedOutput.State);
            Assert.Null(simulatedOutput.CurrentDevice);
            Assert.Equal(IntPtr.Zero, (IntPtr)handleField.GetValue(simulatedOutput)!);

            // Sending after failed Open must be a safe no-op.
            simulatedOutput.SendNoteOn(0, 60, 64);
            Assert.Equal(MidiConnectionState.Error, simulatedOutput.State);
        }

        // 2. Live Microsoft GS Wavetable Synth verification whenever present on Windows.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var midiOutput = new WinMmMidiOutput();
        MidiDeviceInfo? gsSynth = midiOutput.GetDevices().FirstOrDefault(
            static d => d.Name.Contains("Microsoft GS Wavetable Synth", StringComparison.OrdinalIgnoreCase));

        if (gsSynth is null)
        {
            return;
        }

        if (!midiOutput.Open(gsSynth.DeviceIndex, out string? initialError))
        {
            // If GS Synth is busy or unavailable in this environment, verify explicit non-empty error state.
            Assert.False(string.IsNullOrWhiteSpace(initialError));
            Assert.True(midiOutput.State is MidiConnectionState.PortBusy or MidiConnectionState.Error);
            return;
        }

        Assert.NotEqual(IntPtr.Zero, (IntPtr)handleField.GetValue(midiOutput)!);

        bool liveReopenedInvalid = midiOutput.Open(invalidIndex, out string? error);

        Assert.False(liveReopenedInvalid);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal(MidiConnectionState.Error, midiOutput.State);
        Assert.Null(midiOutput.CurrentDevice);
        Assert.Equal(IntPtr.Zero, (IntPtr)handleField.GetValue(midiOutput)!);

        // Sending after failed Open must be a safe no-op, and re-opening GS Synth must succeed cleanly without leaks.
        midiOutput.SendNoteOn(0, 60, 64);
        Assert.True(midiOutput.Open(gsSynth.DeviceIndex, out string? recoverError), recoverError);
        Assert.Equal(MidiConnectionState.Connected, midiOutput.State);
        midiOutput.Close();
    }

    [Fact]
    public void WinMmInterop_GetErrorText_ReturnsNonEmptyDescriptionUsingCharArrayMarshaling()
    {
        string inOk = WinMmInterop.GetMidiInErrorText(WinMmInterop.MMSYSERR_NOERROR);
        string inBad = WinMmInterop.GetMidiInErrorText(WinMmInterop.MMSYSERR_BADDEVICEID);
        string outOk = WinMmInterop.GetMidiOutErrorText(WinMmInterop.MMSYSERR_NOERROR);
        string outBad = WinMmInterop.GetMidiOutErrorText(WinMmInterop.MMSYSERR_BADDEVICEID);

        Assert.False(string.IsNullOrWhiteSpace(inOk));
        Assert.False(string.IsNullOrWhiteSpace(inBad));
        Assert.False(string.IsNullOrWhiteSpace(outOk));
        Assert.False(string.IsNullOrWhiteSpace(outBad));
    }

    [Fact]
    public void WinMmTimerResolutionProvider_AcquireAndIdempotentDispose_SucceedsAndValidatesPeriod()
    {
        var provider = WinMmTimerResolutionProvider.Instance;
        Assert.NotNull(provider);
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.AcquireHighResolution(0));

        IDisposable scope = provider.AcquireHighResolution(1);
        Assert.NotNull(scope);
        scope.Dispose();
        scope.Dispose(); // Idempotent double-dispose must not fail or double-decrement timer period.
    }

    [Fact]
    public void WinMmInputAndOutput_DisposedInstance_CannotOpenAndStaysDisconnected()
    {
        var midiInput = new WinMmMidiInput();
        var midiOutput = new WinMmMidiOutput();

        midiInput.Dispose();
        midiOutput.Dispose();

        Assert.False(midiInput.Open(-1, out string? inError));
        Assert.False(string.IsNullOrWhiteSpace(inError));
        Assert.Equal(MidiConnectionState.Disconnected, midiInput.State);
        Assert.Null(midiInput.CurrentDevice);

        FieldInfo inHandleField = typeof(WinMmMidiInput).GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo acceptingField = typeof(WinMmMidiInput).GetField("_acceptingMessages", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Equal(IntPtr.Zero, (IntPtr)inHandleField.GetValue(midiInput)!);
        Assert.Equal(0, (int)acceptingField.GetValue(midiInput)!);

        Assert.False(midiOutput.Open(-1, out string? outError));
        Assert.False(string.IsNullOrWhiteSpace(outError));
        Assert.Equal(MidiConnectionState.Disconnected, midiOutput.State);
        Assert.Null(midiOutput.CurrentDevice);

        FieldInfo outHandleField = typeof(WinMmMidiOutput).GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Equal(IntPtr.Zero, (IntPtr)outHandleField.GetValue(midiOutput)!);
    }
}
