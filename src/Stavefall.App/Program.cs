using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Rendering;
using Avalonia.Win32;
using SkiaSharp;
using Stavefall.App.Diagnostics;

namespace Stavefall.App;

/// <summary>Application entry point for the Stavefall desktop client.</summary>
public static class Program
{
    private const long SkiaGpuResourceCacheBytes = 256L * 1024;
    private const long SkiaResourceCacheBytes = 256L * 1024;
    private const int SkiaFontCacheBytes = 128 * 1024;
    private const int SkiaFontCacheCount = 64;

    /// <summary>Starts the desktop application using the classic desktop lifetime.</summary>
    [STAThread]
    public static int Main(string[] args)
    {
#if STAVEFALL_BENCHMARK_HOOK
        BenchmarkHook.RecordMainEntry(Stopwatch.GetTimestamp());
#endif
        AppDiagnostics.Initialize();
        SystemTextScale.Current = SystemTextScale.ReadWindowsFactor();
        int exitCode = 1;
        try
        {
            return exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex) { AppDiagnostics.ReportFatal("Program.Main", ex); throw; }
        finally { AppDiagnostics.Shutdown(exitCode); }
    }

    /// <summary>Configures the Avalonia application builder. Kept public for headless UI testing.</summary>
    public static AppBuilder BuildAvaloniaApp()
    {
        SKGraphics.SetResourceCacheTotalByteLimit(SkiaResourceCacheBytes);
        SKGraphics.SetFontCacheLimit(SkiaFontCacheBytes);
        SKGraphics.SetFontCacheCountLimit(SkiaFontCacheCount);
        return AppBuilder.Configure<App>()
            .UseWin32()
            .With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software], CompositionMode = [Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface] })
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = SkiaGpuResourceCacheBytes })
            .UseSkia()
            .AfterSetup(static _ =>
            {
                Type locType = typeof(AvaloniaLocator);
                object? current = locType.GetProperty("Current")?.GetValue(null);
                if (current?.GetType().GetMethod("GetService", [typeof(Type)])?.Invoke(current, [typeof(IRenderTimer)])?.GetType() == typeof(DefaultRenderTimer))
                {
                    object? mutable = locType.GetProperty("CurrentMutable")?.GetValue(null);
                    object? reg = mutable?.GetType().GetMethod("Bind")?.MakeGenericMethod(typeof(IRenderTimer)).Invoke(mutable, null);
                    reg?.GetType().GetMethod("ToConstant")?.MakeGenericMethod(typeof(IRenderTimer)).Invoke(reg, [IdleAwareRenderTimer.EnsureBound()]);
                }
            })
            .LogToTrace();
    }
}

internal class IdleAwareRenderTimer : DispatchProxy, IDisposable
{
    private const int DefaultPulseMs = 400;
    private static readonly TimeSpan FrameInterval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 60);
    private static IdleAwareRenderTimer? s_instance;

    private readonly Lock _sync = new();
    private readonly Timer _timer;
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();
    private Action<TimeSpan>? _tick;
    private long _activeUntilTimestamp;
    private bool _running, _disposed;

    public IdleAwareRenderTimer()
    {
        _timer = new Timer(static state => ((IdleAwareRenderTimer)state!).OnTimerTick(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Pulse(700);
    }

    internal static IRenderTimer EnsureBound()
    {
        IRenderTimer proxy = Create<IRenderTimer, IdleAwareRenderTimer>();
        Volatile.Write(ref s_instance, (IdleAwareRenderTimer)(object)proxy);
        return proxy;
    }

    internal static void PulseIfBound(int durationMs = DefaultPulseMs) => Volatile.Read(ref s_instance)?.Pulse(durationMs);

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case "get_RunsInBackground":
                return true;
            case "add_Tick":
                if (args is [Action<TimeSpan> addHandler])
                {
                    UpdateTick(addHandler, add: true);
                }
                return null;
            case "remove_Tick":
                if (args is [Action<TimeSpan> removeHandler])
                {
                    UpdateTick(removeHandler, add: false);
                }
                return null;
            default:
                return null;
        }
    }

    private void UpdateTick(Action<TimeSpan> handler, bool add)
    {
        lock (_sync)
        {
            _tick = add ? _tick + handler : _tick - handler;
            if (add && !_disposed && _tick is not null && !_running && Stopwatch.GetTimestamp() < _activeUntilTimestamp)
            {
                _running = true;
                _timer.Change(TimeSpan.Zero, FrameInterval);
            }
            else if (!add && _tick is null && _running)
            {
                _running = false;
                if (!_disposed)
                {
                    _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }
        }
    }

    internal void Pulse(int durationMs = DefaultPulseMs)
    {
        long target = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * durationMs) / 1000;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            if (target > _activeUntilTimestamp)
            {
                _activeUntilTimestamp = target;
            }
            if (!_running && _tick is not null)
            {
                _running = true;
                _timer.Change(TimeSpan.Zero, FrameInterval);
            }
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _running = false;
            _tick = null;
        }
        _timer.Dispose();
    }

    private void OnTimerTick()
    {
        Action<TimeSpan>? tick;
        long now = Stopwatch.GetTimestamp();
        lock (_sync)
        {
            tick = _tick;
            if (_disposed || tick is null || now >= _activeUntilTimestamp)
            {
                _running = false;
                if (!_disposed)
                {
                    _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
                return;
            }
        }
        tick.Invoke(Stopwatch.GetElapsedTime(_startTimestamp, now));
    }
}
