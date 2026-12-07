using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Stavefall.Core.Diagnostics;

namespace Stavefall.App.Audio;

/// <summary>Plays audible metronome clicks when MIDI output is unavailable or set to None.</summary>
public interface IMetronomeClickPlayer : IDisposable
{
    /// <summary>Plays an audible metronome click sound asynchronously.</summary>
    void PlayClick(bool isDownbeat);
}

/// <summary>No-op <see cref="IMetronomeClickPlayer"/> used in headless tests and non-Windows hosts.</summary>
public sealed class NullMetronomeClickPlayer : IMetronomeClickPlayer
{
    /// <summary>Gets a shared singleton instance of <see cref="NullMetronomeClickPlayer"/>.</summary>
    public static NullMetronomeClickPlayer Instance { get; } = new();

    /// <inheritdoc />
    public void PlayClick(bool isDownbeat)
    {
    }

    /// <inheritdoc />
    public void Dispose()
    {
    }
}

/// <summary>
/// <see cref="IMetronomeClickPlayer"/> that mixes metronome clicks into the shared
/// <see cref="AudioMixer"/> stream so clicks and piano audio share one audio device.
/// </summary>
public sealed class MixerMetronomeClickPlayer : IMetronomeClickPlayer
{
    private readonly AudioMixer _mixer;
    private readonly WasapiAudioOutput? _audioOutput;
    private volatile bool _disposed;

    /// <summary>Initializes a new <see cref="MixerMetronomeClickPlayer"/> targeting <paramref name="mixer"/>.</summary>
    /// <param name="mixer">Shared audio mixer used to play metronome clicks.</param>
    /// <param name="audioOutput">Optional audio output started automatically on click playback.</param>
    public MixerMetronomeClickPlayer(AudioMixer mixer, WasapiAudioOutput? audioOutput = null)
    {
        _mixer = mixer ?? throw new ArgumentNullException(nameof(mixer));
        _audioOutput = audioOutput;
    }

    /// <inheritdoc />
    public void PlayClick(bool isDownbeat)
    {
        if (_disposed)
        {
            return;
        }

        if (_audioOutput is { IsRunning: false })
        {
            _audioOutput.Start();
        }

        _mixer.TriggerMetronomeClick(isDownbeat);
    }

    /// <inheritdoc />
    public void Dispose() => _disposed = true;
}

/// <summary>Windows <c>winmm.dll</c> <c>PlaySoundW</c> click synthesizer using pre-allocated pinned PCM WAV buffers.</summary>
public sealed class WinMmWaveClickPlayer : IMetronomeClickPlayer
{
    private const uint SndSync = 0x0000;
    private const uint SndAsync = 0x0001;
    private const uint SndNodefault = 0x0002;
    private const uint SndMemory = 0x0004;
    private const string LogCategory = "MetronomeAudio";
    private const int MaxLoggedAudioFailures = 3;

    private readonly object _sync = new();
    private GCHandle _downbeatHandle;
    private GCHandle _regularHandle;
    private IntPtr _downbeatPtr;
    private IntPtr _regularPtr;
    private int _loggedFailures;
    private bool _disposed;

    /// <summary>Initializes a new instance of <see cref="WinMmWaveClickPlayer"/> and pins PCM WAV buffers.</summary>
    public WinMmWaveClickPlayer()
    {
        _downbeatHandle = GCHandle.Alloc(CreateClickWavBuffer(1200.0, 36, 0.55), GCHandleType.Pinned);
        _regularHandle = GCHandle.Alloc(CreateClickWavBuffer(880.0, 30, 0.42), GCHandleType.Pinned);
        _downbeatPtr = _downbeatHandle.AddrOfPinnedObject();
        _regularPtr = _regularHandle.AddrOfPinnedObject();
    }

    /// <summary>Finalizes the <see cref="WinMmWaveClickPlayer"/> and releases pinned WAV buffer handles.</summary>
    ~WinMmWaveClickPlayer() => Dispose(disposing: false);

    /// <inheritdoc />
    public void PlayClick(bool isDownbeat)
    {
        lock (_sync)
        {
            if (_disposed || !OperatingSystem.IsWindows())
            {
                return;
            }
            IntPtr ptr = isDownbeat ? _downbeatPtr : _regularPtr;
            if (ptr == IntPtr.Zero)
            {
                return;
            }
            try
            {
                _ = PlaySoundW(ptr, IntPtr.Zero, SndMemory | SndAsync | SndNodefault);
            }
            catch (Exception ex) when (_loggedFailures < MaxLoggedAudioFailures)
            {
                _loggedFailures++;
                AppLog.Warn(LogCategory, "WinMM PlaySoundW failed while playing metronome click.", ex);
            }
            catch (Exception) { }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _downbeatPtr = IntPtr.Zero;
            _regularPtr = IntPtr.Zero;
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    _ = PlaySoundW(IntPtr.Zero, IntPtr.Zero, SndSync);
                }
                catch (Exception ex) when (disposing && !Environment.HasShutdownStarted && _loggedFailures < MaxLoggedAudioFailures)
                {
                    _loggedFailures++;
                    AppLog.Warn(LogCategory, "WinMM PlaySoundW stop failed during metronome disposal.", ex);
                }
                catch (Exception) { }
            }

            if (_downbeatHandle.IsAllocated)
            {
                _downbeatHandle.Free();
            }
            if (_regularHandle.IsAllocated)
            {
                _regularHandle.Free();
            }
        }
    }

    /// <summary>Builds an in-memory 44.1 kHz 16-bit mono PCM WAV buffer containing a decayed click.</summary>
    public static byte[] CreateClickWavBuffer(double frequencyHz, int durationMs, double amplitude)
    {
        const int sampleRate = 44100;
        const int headerBytes = 44;
        int sampleCount = Math.Max(1, sampleRate * Math.Max(1, durationMs) / 1000);
        int dataBytes = sampleCount * 2;
        byte[] buffer = new byte[headerBytes + dataBytes];
        Span<byte> span = buffer;
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), 36 + dataBytes);
        "WAVEfmt "u8.CopyTo(span.Slice(8, 8));
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(22, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(28, 4), sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(32, 2), 2);
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(34, 2), 16);
        "data"u8.CopyTo(span.Slice(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(40, 4), dataBytes);
        for (int i = 0; i < sampleCount; i++)
        {
            double t = (double)i / sampleRate;
            double wave = Math.Sin(2.0 * Math.PI * frequencyHz * t) * 0.75 + Math.Sin(3.0 * Math.PI * frequencyHz * t) * 0.25;
            short sample = (short)Math.Clamp(wave * Math.Exp(-7.5 * i / sampleCount) * amplitude * short.MaxValue, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(headerBytes + i * 2, 2), sample);
        }
        return buffer;
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode, SetLastError = false)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySoundW(IntPtr pszSound, IntPtr hmod, uint fdwSound);
}
