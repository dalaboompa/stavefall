using System.Runtime.InteropServices;
using Stavefall.Core.Midi;

namespace Stavefall.Midi.Interop;

/// <summary>Direct P/Invoke bindings to the inbox Windows Multimedia API (<c>winmm.dll</c>).</summary>
internal static class WinMmInterop
{
    internal const int MAXPNAMELEN = 32;
    internal const uint MMSYSERR_NOERROR = 0;
    internal const uint MMSYSERR_BADDEVICEID = 2;
    internal const uint MMSYSERR_ALLOCATED = 4;
    internal const uint MMSYSERR_INVALHANDLE = 5;
    internal const uint MIDIERR_STILLPLAYING = 65;
    internal const uint TIMERR_NOERROR = 0;
    internal const uint CALLBACK_NULL = 0x00000000u;
    internal const uint CALLBACK_FUNCTION = 0x00030000u;
    internal const uint MIM_CLOSE = 0x03C2u;
    internal const uint MIM_DATA = 0x03C3u;
    internal const uint MIM_ERROR = 0x03C5u;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate void MidiInProc(IntPtr hMidiIn, uint wMsg, IntPtr dwInstance, UIntPtr dwParam1, UIntPtr dwParam2);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MIDIINCAPSW
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MAXPNAMELEN)]
        public string szPname;
        public uint dwSupport;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MIDIOUTCAPSW
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MAXPNAMELEN)]
        public string szPname;
        public ushort wTechnology;
        public ushort wVoices;
        public ushort wNotes;
        public ushort wChannelMask;
        public uint dwSupport;
    }

    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint midiInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] internal static extern uint midiInGetDevCapsW(UIntPtr uDeviceID, out MIDIINCAPSW lpMidiInCaps, uint cbMidiInCaps);
    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint midiInOpen(out IntPtr lphMidiIn, uint uDeviceID, MidiInProc dwCallback, IntPtr dwCallbackInstance, uint dwFlags);
    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint midiInStart(IntPtr hMidiIn);
    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint midiInStop(IntPtr hMidiIn);
    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint midiInReset(IntPtr hMidiIn);
    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint midiInClose(IntPtr hMidiIn);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] internal static extern uint midiInGetErrorTextW(uint mmrError, [Out] char[] lpText, uint cchText);

    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint midiOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] internal static extern uint midiOutGetDevCapsW(UIntPtr uDeviceID, out MIDIOUTCAPSW lpMidiOutCaps, uint cbMidiOutCaps);
    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint midiOutOpen(out IntPtr lphMidiOut, uint uDeviceID, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);
    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint midiOutShortMsg(IntPtr hMidiOut, uint dwMsg);
    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint midiOutReset(IntPtr hMidiOut);
    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint midiOutClose(IntPtr hMidiOut);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] internal static extern uint midiOutGetErrorTextW(uint mmrError, [Out] char[] lpText, uint cchText);

    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint timeEndPeriod(uint uPeriod);

    internal static string GetMidiInErrorText(uint mmrError) => GetErrorText(mmrError, isInput: true);
    internal static string GetMidiOutErrorText(uint mmrError) => GetErrorText(mmrError, isInput: false);

    private static string GetErrorText(uint mmrError, bool isInput)
    {
        char[] buffer = new char[256];
        uint result = isInput ? midiInGetErrorTextW(mmrError, buffer, 256) : midiOutGetErrorTextW(mmrError, buffer, 256);
        if (result == MMSYSERR_NOERROR)
        {
            int nullIndex = Array.IndexOf(buffer, '\0');
            string text = new string(buffer, 0, nullIndex >= 0 ? nullIndex : buffer.Length).Trim();
            if (text.Length > 0)
            {
                return text;
            }
        }

        return $"WinMM MIDI {(isInput ? "input" : "output")} error (code {mmrError}).";
    }
}

internal static class WinMmDeviceListHelper
{
    [ThreadStatic] private static List<MidiDeviceInfo>? t_scratch;
    [ThreadStatic] private static Dictionary<DeviceIdentityKey, int>? t_ordinalCounts;

    internal static IReadOnlyList<MidiDeviceInfo> EnumerateWinMmDevices(uint count, bool isInput, ref IReadOnlyList<MidiDeviceInfo>? cache)
    {
        if (count == 0)
        {
            return [];
        }
        List<MidiDeviceInfo> scratch = t_scratch ??= new List<MidiDeviceInfo>(16);
        Dictionary<DeviceIdentityKey, int> counts = t_ordinalCounts ??= new Dictionary<DeviceIdentityKey, int>(16);
        scratch.Clear();
        counts.Clear();
        try
        {
            uint inSize = (uint)Marshal.SizeOf<WinMmInterop.MIDIINCAPSW>();
            uint outSize = (uint)Marshal.SizeOf<WinMmInterop.MIDIOUTCAPSW>();
            for (uint i = 0; i < count; i++)
            {
                string? rawName;
                ushort mid, pid;
                uint ver;
                if (isInput)
                {
                    if (WinMmInterop.midiInGetDevCapsW((UIntPtr)i, out WinMmInterop.MIDIINCAPSW caps, inSize) != WinMmInterop.MMSYSERR_NOERROR)
                    {
                        continue;
                    }
                    (rawName, mid, pid, ver) = (caps.szPname, caps.wMid, caps.wPid, caps.vDriverVersion);
                }
                else
                {
                    if (WinMmInterop.midiOutGetDevCapsW((UIntPtr)i, out WinMmInterop.MIDIOUTCAPSW caps, outSize) != WinMmInterop.MMSYSERR_NOERROR)
                    {
                        continue;
                    }
                    (rawName, mid, pid, ver) = (caps.szPname, caps.wMid, caps.wPid, caps.vDriverVersion);
                }

                string trimmed = rawName?.Trim() ?? string.Empty;
                string name = trimmed.Length > 0 ? trimmed : $"MIDI {(isInput ? "Input" : "Output")} {i}";
                var key = new DeviceIdentityKey(name, mid, pid, ver);
                int ordinal = counts.TryGetValue(key, out int existing) ? existing : 0;
                counts[key] = ordinal + 1;
                scratch.Add(new MidiDeviceInfo((int)i, name, MidiDeviceInfo.MatchesRolandOrFp10(name), mid, pid, ver, ordinal));
            }

            if (scratch.Count == 0)
            {
                return [];
            }
            IReadOnlyList<MidiDeviceInfo>? cached = Volatile.Read(ref cache);
            if (cached is not null && cached.Count == scratch.Count)
            {
                bool same = true;
                for (int i = 0; i < scratch.Count; i++)
                {
                    if (!DeviceExactEqual(cached[i], scratch[i], scratch[i].DuplicateOrdinal))
                    {
                        same = false;
                        break;
                    }
                }
                if (same)
                {
                    return cached;
                }
            }

            IReadOnlyList<MidiDeviceInfo> next = Array.AsReadOnly(scratch.ToArray());
            Volatile.Write(ref cache, next);
            return next;
        }
        finally { scratch.Clear(); counts.Clear(); }
    }

    internal static IReadOnlyList<MidiDeviceInfo> NormalizeDeviceOrdinals(IReadOnlyList<MidiDeviceInfo> raw, IReadOnlyList<MidiDeviceInfo>? cachedPrevious = null)
    {
        if (ReferenceEquals(raw, cachedPrevious))
        {
            return cachedPrevious;
        }
        if (raw.Count == 0)
        {
            return cachedPrevious is { Count: 0 } ? cachedPrevious : raw;
        }

        Dictionary<DeviceIdentityKey, int> counts = t_ordinalCounts ??= new Dictionary<DeviceIdentityKey, int>(16);
        counts.Clear();
        try
        {
            MidiDeviceInfo[]? normalized = null;
            bool matchesPrev = cachedPrevious is not null && cachedPrevious.Count == raw.Count;
            for (int i = 0; i < raw.Count; i++)
            {
                MidiDeviceInfo d = raw[i];
                var key = new DeviceIdentityKey(d.Name, d.ManufacturerId, d.ProductId, d.DriverVersion);
                int ordinal = counts.TryGetValue(key, out int existing) ? existing : 0;
                counts[key] = ordinal + 1;
                if (d.DuplicateOrdinal != ordinal && normalized is null)
                {
                    normalized = new MidiDeviceInfo[raw.Count];
                    for (int j = 0; j < i; j++)
                    {
                        normalized[j] = raw[j];
                    }
                }

                if (normalized is not null)
                {
                    normalized[i] = d.DuplicateOrdinal == ordinal ? d : d with
                    {
                        DuplicateOrdinal = ordinal
                    };
                }
                if (matchesPrev && !DeviceExactEqual(cachedPrevious![i], d, ordinal))
                {
                    matchesPrev = false;
                }
            }

            return matchesPrev ? cachedPrevious! : (normalized is not null ? Array.AsReadOnly(normalized) : raw);
        }
        finally { counts.Clear(); }
    }

    internal static bool DeviceListsEqual(IReadOnlyList<MidiDeviceInfo> a, IReadOnlyList<MidiDeviceInfo> b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }
        if (a.Count != b.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Count; i++)
        {
            if (!DeviceExactEqual(a[i], b[i], b[i].DuplicateOrdinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool DeviceExactEqual(MidiDeviceInfo a, MidiDeviceInfo b, int expectedBOrdinal)
        => a.DeviceIndex == b.DeviceIndex && string.Equals(a.Name, b.Name, StringComparison.Ordinal)
            && a.ManufacturerId == b.ManufacturerId && a.ProductId == b.ProductId && a.DriverVersion == b.DriverVersion && a.DuplicateOrdinal == expectedBOrdinal;

    private readonly struct DeviceIdentityKey(string name, ushort mid, ushort pid, uint ver) : IEquatable<DeviceIdentityKey>
    {
        private readonly string _name = name;
        private readonly ushort _mid = mid, _pid = pid;
        private readonly uint _ver = ver;

        public bool Equals(DeviceIdentityKey other)
            => _mid == other._mid && _pid == other._pid && _ver == other._ver && string.Equals(_name, other._name, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is DeviceIdentityKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(_name ?? string.Empty), _mid, _pid, _ver);
    }
}
