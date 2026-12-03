using Stavefall.Core.Diagnostics;
using Stavefall.Core.Practice;
using Stavefall.Midi.Interop;

namespace Stavefall.Midi;

/// <summary>Windows Multimedia (<c>winmm.dll</c>) <see cref="ITimerResolutionProvider"/> using <c>timeBeginPeriod</c>/<c>timeEndPeriod</c>.</summary>
public sealed class WinMmTimerResolutionProvider : ITimerResolutionProvider
{
    private const string LogCategory = "WinMmTimerResolutionProvider";

    /// <summary>Gets a shared singleton <see cref="WinMmTimerResolutionProvider"/> instance.</summary>
    public static WinMmTimerResolutionProvider Instance { get; } = new();

    /// <summary>Initializes a new instance of <see cref="WinMmTimerResolutionProvider"/>.</summary>
    public WinMmTimerResolutionProvider()
    {
    }

    /// <inheritdoc />
    public IDisposable AcquireHighResolution(uint periodMs = 1)
    {
        ArgumentOutOfRangeException.ThrowIfZero(periodMs);
        if (!OperatingSystem.IsWindows())
        {
            return NullTimerResolutionProvider.Instance.AcquireHighResolution(periodMs);
        }

        try
        {
            uint result = WinMmInterop.timeBeginPeriod(periodMs);
            if (result == WinMmInterop.TIMERR_NOERROR)
            {
                return new TimerResolutionScope(periodMs);
            }
            AppLog.Warn(LogCategory, $"timeBeginPeriod({periodMs}) failed with MMRESULT {result}.");
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, $"timeBeginPeriod({periodMs}) threw an exception.", ex);
        }

        return NullTimerResolutionProvider.Instance.AcquireHighResolution(periodMs);
    }

    private sealed class TimerResolutionScope(uint periodMs) : IDisposable
    {
        private int _disposed;

        ~TimerResolutionScope() => ReleaseCore(fromFinalizer: true);

        public void Dispose()
        {
            ReleaseCore(fromFinalizer: false);
            GC.SuppressFinalize(this);
        }

        private void ReleaseCore(bool fromFinalizer)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0 || !OperatingSystem.IsWindows() || (fromFinalizer && Environment.HasShutdownStarted))
            {
                return;
            }

            try
            {
                uint result = WinMmInterop.timeEndPeriod(periodMs);
                if (result != WinMmInterop.TIMERR_NOERROR)
                {
                    AppLog.Warn(LogCategory, $"timeEndPeriod({periodMs}) failed with MMRESULT {result}.");
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(LogCategory, $"timeEndPeriod({periodMs}) threw an exception.", ex);
            }
        }
    }
}
