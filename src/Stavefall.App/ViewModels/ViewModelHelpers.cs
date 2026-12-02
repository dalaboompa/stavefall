using Avalonia;
using Avalonia.Threading;
using Stavefall.App.Controls;

namespace Stavefall.App.ViewModels;

internal struct CtsSlot
{
    private CancellationTokenSource? _current;

    public CancellationTokenSource Begin(CancellationToken externalToken, out CancellationToken token)
    {
        CancellationTokenSource next = externalToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(externalToken)
            : new CancellationTokenSource();
        Interlocked.Exchange(ref _current, next)?.Cancel();
        token = next.Token;
        return next;
    }

    public void Cancel() => Interlocked.Exchange(ref _current, null)?.Cancel();

    public void Complete(CancellationTokenSource cts)
    {
        Interlocked.CompareExchange(ref _current, null, cts);
        cts.Dispose();
    }
}

internal static class ViewModelHelpers
{
    internal static void PostResync(Action raiseChanged)
    {
        if (Application.Current is not null)
        {
            Dispatcher.UIThread.Post(raiseChanged, DispatcherPriority.Normal);
        }
    }

    internal static string FormatNoteName(int pitch) =>
        pitch is < 0 or > 127 ? "—" : $"{SkiaRenderCache.PitchClassNames[pitch % 12]}{(pitch / 12) - 1}";

    internal static string FormatSplitPointLabel(int pitch)
    {
        int clamped = Math.Clamp(pitch, 0, 127);
        return $"{FormatNoteName(clamped)} (MIDI {clamped})";
    }
}
