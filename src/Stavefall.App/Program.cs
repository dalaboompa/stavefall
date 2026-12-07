#if STAVEFALL_BENCHMARK_HOOK
using System.Diagnostics;
#endif
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SkiaSharp;
using Stavefall.App.Diagnostics;
using WinRT;

namespace Stavefall.App;

/// <summary>Application entry point for the Stavefall WinUI 3 desktop client.</summary>
public static class Program
{
    private const long SkiaResourceCacheBytes = 16L * 1024 * 1024;
    private const int SkiaFontCacheBytes = 4 * 1024 * 1024;
    private const int SkiaFontCacheCount = 256;

    /// <summary>Initializes diagnostics, Skia caches, COM/WinRT marshalling, and starts the WinUI 3 application loop.</summary>
    [STAThread]
    public static int Main(string[] args)
    {
#if STAVEFALL_BENCHMARK_HOOK
        BenchmarkHook.RecordMainEntry(Stopwatch.GetTimestamp());
#endif
        AppDiagnostics.Initialize();
        SKGraphics.SetResourceCacheTotalByteLimit(SkiaResourceCacheBytes);
        SKGraphics.SetFontCacheLimit(SkiaFontCacheBytes);
        SKGraphics.SetFontCacheCountLimit(SkiaFontCacheCount);

        string? startupFilePath = App.TryExtractSupportedSongPath(args);
        int exitCode = 1;
        try
        {
            XamlCheckProcessRequirements();
            ComWrappersSupport.InitializeComWrappers();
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
            AppDiagnostics.Shutdown(exitCode);
        }
    }

    [DllImport("Microsoft.ui.xaml.dll")]
    private static extern void XamlCheckProcessRequirements();
}
