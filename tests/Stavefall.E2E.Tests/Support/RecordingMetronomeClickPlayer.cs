using Stavefall.App.Audio;

namespace Stavefall.E2E.Tests.Support;

internal sealed class RecordingMetronomeClickPlayer : IMetronomeClickPlayer
{
    private readonly object _sync = new();
    private int _playCount;
    private int _downbeatCount;
    private int _regularBeatCount;
    private bool _disposed;

    public int PlayCount
    {
        get
        {
            lock (_sync)
                return _playCount;
        }
    }

    public int DownbeatCount
    {
        get
        {
            lock (_sync)
                return _downbeatCount;
        }
    }

    public int RegularBeatCount
    {
        get
        {
            lock (_sync)
                return _regularBeatCount;
        }
    }

    public bool IsDisposed
    {
        get
        {
            lock (_sync)
                return _disposed;
        }
    }

    public void PlayClick(bool isDownbeat)
    {
        lock (_sync)
        {
            _playCount++;
            if (isDownbeat)
            {
                _downbeatCount++;
            }
            else
            {
                _regularBeatCount++;
            }
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _playCount = 0;
            _downbeatCount = 0;
            _regularBeatCount = 0;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
        }
    }
}
