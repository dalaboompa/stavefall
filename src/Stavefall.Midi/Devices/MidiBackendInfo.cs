namespace Stavefall.Midi.Devices;

/// <summary>Identifies the Windows MIDI backend used by <c>Stavefall.Midi</c>.</summary>
public static class MidiBackendInfo
{
    /// <summary>Gets the display name of the native Windows MIDI backend.</summary>
    public static string BackendName => "WinRT MIDI + WinMM (winmm.dll)";
}
