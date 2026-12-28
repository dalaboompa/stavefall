using Stavefall.Core.Models;

namespace Stavefall.App.ViewModels;

internal struct CtsSlot
{
    private Lock? _sync;
    private CancellationTokenSource? _current;
    private bool _disposed;

    public CancellationTokenSource Begin(CancellationToken externalToken, out CancellationToken token)
    {
        CancellationTokenSource next = externalToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(externalToken) : new();
        token = next.Token;
        lock (EnsureLock())
        {
            if (_disposed)
            {
                SafeCancel(next);
                return next;
            }
            CancellationTokenSource? prev = _current;
            _current = next;
            SafeCancel(prev);
        }
        return next;
    }

    public void Cancel()
    {
        lock (EnsureLock())
        {
            CancellationTokenSource? prev = _current;
            _current = null;
            SafeCancel(prev);
        }
    }

    public void Complete(CancellationTokenSource cts)
    {
        lock (EnsureLock())
        {
            if (ReferenceEquals(_current, cts))
            {
                _current = null;
            }
            SafeDispose(cts);
        }
    }

    public void Dispose()
    {
        lock (EnsureLock())
        {
            _disposed = true;
            CancellationTokenSource? prev = _current;
            _current = null;
            SafeCancel(prev);
            SafeDispose(prev);
        }
    }

    private Lock EnsureLock() => LazyInitializer.EnsureInitialized(ref _sync, static () => new Lock());

    private static void SafeCancel(CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void SafeDispose(CancellationTokenSource? cts)
    {
        try
        {
            cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

internal static class ViewModelHelpers
{
    internal static readonly string[] PitchClassNames = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    internal static bool IsActivePlaybackState(PracticeState state) =>
        state is PracticeState.Playing or PracticeState.CountingIn or PracticeState.WaitingForChord or PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey;

    internal static void PostResync(Action raiseChanged)
    {
        IUiDispatcher dispatcher = UiPlatformServices.Dispatcher;
        if (dispatcher.IsActive)
        {
            dispatcher.Post(raiseChanged);
        }
    }

    internal static void DispatchToUi(Action action)
    {
        IUiDispatcher dispatcher = UiPlatformServices.Dispatcher;
        if (dispatcher.IsActive && !dispatcher.HasThreadAccess)
        {
            dispatcher.Post(action);
        }
        else
        {
            action();
        }
    }

    internal static void DispatchToUi<T>(Action<T> action, T state)
    {
        IUiDispatcher dispatcher = UiPlatformServices.Dispatcher;
        if (dispatcher.IsActive && !dispatcher.HasThreadAccess)
        {
            dispatcher.Post(action, state);
        }
        else
        {
            action(state);
        }
    }

    internal static string FormatNoteName(int pitch) => pitch is < 0 or > 127 ? "—" : $"{PitchClassNames[pitch % 12]}{(pitch / 12) - 1}";

    internal static string FormatSplitPointLabel(int pitch)
    {
        int clamped = Math.Clamp(pitch, 0, 127);
        return $"{FormatNoteName(clamped)} (MIDI {clamped})";
    }
}
