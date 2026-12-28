using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Stavefall.App.Diagnostics;
using Stavefall.App.Platform;
using Stavefall.App.ViewModels;
using Windows.ApplicationModel.Activation;
using Windows.Storage;

namespace Stavefall.App;

/// <summary>WinUI 3 application root configuring Fluent 2 resources, platform services, and main window startup.</summary>
public partial class App : Application
{
    private static readonly string[] SupportedSongExtensions = [".mid", ".midi", ".musicxml", ".mxl", ".xml"];

    private readonly string? _startupFilePath;
    private MainWindow? _mainWindow;

    /// <summary>Initializes a new instance of <see cref="App"/>.</summary>
    public App() : this(null)
    {
    }

    /// <summary>Initializes a new instance of <see cref="App"/> with an optional CLI song file path.</summary>
    internal App(string? startupFilePath)
    {
        _startupFilePath = startupFilePath;
        InitializeComponent();
        AppDiagnostics.AttachUiThreadHandler(report =>
        {
            Microsoft.UI.Xaml.UnhandledExceptionEventHandler handler = (_, e) =>
                report("Microsoft.UI.Xaml.Application.UnhandledException", e.Exception, !e.Handled);
            UnhandledException += handler;
            return () => UnhandledException -= handler;
        });
    }

    /// <summary>Gets the active <see cref="MainWindow"/> instance, if created.</summary>
    public MainWindow? MainWindow => _mainWindow;

    /// <summary>Returns <see langword="true"/> when <paramref name="path"/> has a supported MIDI or MusicXML extension.</summary>
    internal static bool IsSupportedSongPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        string trimmed = path.Trim().Trim('"');
        string ext = Path.GetExtension(trimmed);
        for (int i = 0; i < SupportedSongExtensions.Length; i++)
        {
            if (string.Equals(ext, SupportedSongExtensions[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Extracts the first supported MIDI or MusicXML song path from command-line or activation candidate strings.</summary>
    internal static string? TryExtractSupportedSongPath(IEnumerable<string?>? candidates)
    {
        if (candidates is null)
        {
            return null;
        }
        foreach (string? raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            string candidate = raw.Trim().Trim('"');
            if (candidate.StartsWith('-') || candidate.StartsWith('/'))
            {
                continue;
            }
            if (IsSupportedSongPath(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    /// <inheritdoc />
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        var dispatcher = new WinUiDispatcher(DispatcherQueue.GetForCurrentThread());
        var themeService = new WinUiThemeService(dispatcher);
        UiPlatformServices.Dispatcher = dispatcher;
        UiPlatformServices.ThemeService = themeService;

        string? initialFile = ResolveActivationFilePath(_startupFilePath, args);
        MainViewModel vm = MainViewModel.CreateForDesktopStartup();
        AppDiagnostics.SetPersistenceFlushCallback(vm.FlushPersistence);
        _mainWindow = new MainWindow(vm, themeService, initialFile);
        _mainWindow.Activate();
    }

    private static string? ResolveActivationFilePath(string? cliFilePath, Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        if (!string.IsNullOrWhiteSpace(cliFilePath) && IsSupportedSongPath(cliFilePath))
        {
            return cliFilePath.Trim().Trim('"');
        }

        try
        {
            AppActivationArguments activated = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activated.Kind == ExtendedActivationKind.File && activated.Data is IFileActivatedEventArgs fileArgs && fileArgs.Files is not null)
            {
                for (int i = 0; i < fileArgs.Files.Count; i++)
                {
                    if (fileArgs.Files[i] is IStorageItem item && IsSupportedSongPath(item.Path))
                    {
                        return item.Path;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException or TypeInitializationException)
        {
        }

        return TryExtractSupportedSongPath([args?.Arguments]);
    }
}
