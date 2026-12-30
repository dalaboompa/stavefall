#if STAVEFALL_BENCHMARK_HOOK
using System.Diagnostics;
#endif
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using SkiaSharp;
using Stavefall.App.Diagnostics;
using Stavefall.Core.Diagnostics;
using WinRT;

namespace Stavefall.App;

/// <summary>Application entry point for the Stavefall WinUI 3 desktop client.</summary>
public static class Program
{
    private const string DataDirEnvVar = "STAVEFALL_DATA_DIR";
    private const long SkiaResourceCacheBytes = 16L * 1024 * 1024;
    private const int SkiaFontCacheBytes = 4 * 1024 * 1024;
    private const int SkiaFontCacheCount = 256;
    private static readonly TimeSpan ActivationRedirectTimeout = TimeSpan.FromSeconds(5);
    private static int s_skiaCachesConfigured;

    /// <summary>Initializes diagnostics, single-instance activation redirection, COM/WinRT marshalling, and starts the WinUI 3 application loop.</summary>
    [STAThread]
    public static int Main(string[] args)
    {
#if STAVEFALL_BENCHMARK_HOOK
        BenchmarkHook.RecordMainEntry(Stopwatch.GetTimestamp());
#endif
        AppDiagnostics.Initialize();

        string? startupFilePath = App.TryExtractSupportedSongPath(args);
        AppInstance? registeredInstance = null;
        int exitCode = 1;
        try
        {
            XamlCheckProcessRequirements();
            ComWrappersSupport.InitializeComWrappers();

            if (TryRedirectActivation(out registeredInstance))
            {
                exitCode = 0;
                return exitCode;
            }

            Application.Start(_p =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App(startupFilePath);
            });
            exitCode = 0;
            return exitCode;
        }
        catch (Exception ex)
        {
            AppDiagnostics.ReportFatal("Program.Main", ex);
            throw;
        }
        finally
        {
            if (registeredInstance is not null)
            {
                try
                {
                    registeredInstance.Activated -= OnInstanceActivated;
                    registeredInstance.UnregisterKey();
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException)
                {
                    AppLog.Warn("Program", "Ignoring AppInstance unregister failure during shutdown.", ex);
                }
            }
            AppDiagnostics.Shutdown(exitCode);
        }
    }

    /// <summary>Builds the canonical single-instance registration key, scoped per <c>STAVEFALL_DATA_DIR</c> when isolated.</summary>
    internal static string BuildInstanceKey(string? dataDirOverride)
    {
        if (string.IsNullOrWhiteSpace(dataDirOverride))
        {
            return "Stavefall.MainInstance";
        }

        string canonical;
        try
        {
            canonical = Path.GetFullPath(dataDirOverride.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            canonical = dataDirOverride.Trim().ToUpperInvariant();
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return "Stavefall.DataDir." + Convert.ToHexString(hash.AsSpan(0, 8));
    }

    /// <summary>Configures SkiaSharp resource and glyph cache limits lazily once the main window has loaded.</summary>
    internal static void ConfigureSkiaCachesOnce()
    {
        if (Interlocked.Exchange(ref s_skiaCachesConfigured, 1) != 0)
        {
            return;
        }
        SKGraphics.SetResourceCacheTotalByteLimit(SkiaResourceCacheBytes);
        SKGraphics.SetFontCacheLimit(SkiaFontCacheBytes);
        SKGraphics.SetFontCacheCountLimit(SkiaFontCacheCount);
    }

    /// <summary>Executes an activation redirect off the STA thread with bounded wait, fault observation, and safe fallback on failure.</summary>
    internal static bool WaitForActivationRedirect(Func<Task> redirectAction, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(redirectAction);
        try
        {
            Task<bool> redirectTask = Task.Run(async () =>
            {
                try
                {
                    await redirectAction().ConfigureAwait(false);
                    return true;
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException or OperationCanceledException)
                {
                    AppLog.Warn("Program", "Single-instance activation redirect failed; continuing startup in current process.", ex);
                    return false;
                }
            });
            _ = redirectTask.ContinueWith(
                static t => AppLog.Warn("Program", "Timed-out single-instance activation redirect faulted.", t.Exception?.GetBaseException()),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            if (!redirectTask.Wait(timeout))
            {
                AppLog.Warn("Program", "Single-instance activation redirect timed out; exiting secondary process.");
                return true;
            }

            return redirectTask.Result;
        }
        catch (AggregateException ex)
        {
            AppLog.Warn("Program", "Single-instance activation redirect faulted; continuing startup in current process.", ex.Flatten().InnerException ?? ex);
            return false;
        }
    }

    private static bool TryRedirectActivation(out AppInstance? primaryInstance)
    {
        primaryInstance = null;
        try
        {
            string key = BuildInstanceKey(Environment.GetEnvironmentVariable(DataDirEnvVar));
            AppActivationArguments activatedArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
            AppInstance instance = AppInstance.FindOrRegisterForKey(key);
            if (instance.IsCurrent)
            {
                instance.Activated += OnInstanceActivated;
                primaryInstance = instance;
                return false;
            }

            // Redirect off the STA thread so COM/WinRT marshalling does not deadlock.
            return WaitForActivationRedirect(() => instance.RedirectActivationToAsync(activatedArgs).AsTask(), ActivationRedirectTimeout);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException or TypeInitializationException or DllNotFoundException or AggregateException)
        {
            AppLog.Warn("Program", "Single-instance AppInstance registration unavailable; continuing startup in current process.", ex);
            return false;
        }
    }

    private static void OnInstanceActivated(object? sender, AppActivationArguments args) =>
        App.OnRedirectedActivation(args);

    [DllImport("Microsoft.ui.xaml.dll")]
    private static extern void XamlCheckProcessRequirements();
}
