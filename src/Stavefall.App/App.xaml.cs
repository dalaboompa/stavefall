using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Stavefall.App.Diagnostics;
using Stavefall.App.Platform;
using Stavefall.App.ViewModels;
using Stavefall.Core.Diagnostics;
using Windows.ApplicationModel.Activation;
using Windows.Storage;

namespace Stavefall.App;

/// <summary>WinUI 3 application root configuring Fluent 2 resources, platform services, and main window startup.</summary>
public partial class App : Application
{
    private const string LogCategory = "App";
    private static readonly string[] SupportedSongExtensions = [".mid", ".midi", ".musicxml", ".mxl", ".xml"];
    private static readonly Lock ActivationSync = new();
    private static App? s_current;
    private static string? s_pendingRedirectedFilePath;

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
        lock (ActivationSync)
        {
            s_current = this;
        }

        InitializeComponent();
        AppDiagnostics.AttachUiThreadHandlerWithMessage(report =>
        {
            Microsoft.UI.Xaml.UnhandledExceptionEventHandler handler = (_, e) =>
            {
                string? detailMessage = string.IsNullOrWhiteSpace(e.Message) ? null : e.Message;
                Exception ex = e.Exception ?? new InvalidOperationException(
                    detailMessage ?? "WinUI unhandled exception (null Exception).");
                report("Microsoft.UI.Xaml.Application.UnhandledException", ex, detailMessage, !e.Handled);
            };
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
        string ext = Path.GetExtension(path.Trim().Trim('"'));
        return Array.Exists(SupportedSongExtensions, e => string.Equals(ext, e, StringComparison.OrdinalIgnoreCase));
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
            if (!candidate.StartsWith('-') && !candidate.StartsWith('/') && IsSupportedSongPath(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>Splits a raw command-line argument string (respecting quoted paths) and returns the first supported song path.</summary>
    internal static string? TryExtractSupportedSongPathFromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }
        string trimmed = commandLine.Trim();
        if (!trimmed.Contains('"', StringComparison.Ordinal)
            && !trimmed.StartsWith('-')
            && !trimmed.StartsWith('/')
            && !trimmed.Contains(".exe ", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains(" -", StringComparison.Ordinal)
            && Path.IsPathRooted(trimmed)
            && IsSupportedSongPath(trimmed))
        {
            return trimmed;
        }
        var tokens = new List<string>();
        bool inQuotes = false;
        int start = 0;
        for (int i = 0; i < commandLine.Length; i++)
        {
            char ch = commandLine[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (i > start)
                {
                    tokens.Add(commandLine[start..i]);
                }
                start = i + 1;
            }
        }
        if (start < commandLine.Length)
        {
            tokens.Add(commandLine[start..]);
        }
        return TryExtractSupportedSongPath(tokens);
    }

    /// <summary>Routes a single-instance redirected activation onto the active <see cref="MainWindow"/>.</summary>
    internal static void OnRedirectedActivation(AppActivationArguments? activated)
    {
        string? filePath = ExtractSongPathFromActivationArgs(activated);
        MainWindow? window;
        lock (ActivationSync)
        {
            window = s_current?._mainWindow;
            if (window is null)
            {
                if (!string.IsNullOrWhiteSpace(filePath))
                {
                    s_pendingRedirectedFilePath = filePath;
                }
                return;
            }
        }
        window.HandleRedirectedActivation(filePath);
    }

    /// <inheritdoc />
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        var dispatcher = new WinUiDispatcher(DispatcherQueue.GetForCurrentThread());
        var themeService = new WinUiThemeService(dispatcher);
        UiPlatformServices.Dispatcher = dispatcher;
        UiPlatformServices.ThemeService = themeService;

        MainViewModel vm = MainViewModel.CreateForDesktopStartup();
        AppDiagnostics.SetPersistenceFlushCallback(vm.FlushPersistence);

        string? initialFile = ResolveActivationFilePath(_startupFilePath, args);
        string? pendingRedirected;
        MainWindow window = new(vm, themeService, initialFile);
        lock (ActivationSync)
        {
            _mainWindow = window;
            pendingRedirected = s_pendingRedirectedFilePath;
            s_pendingRedirectedFilePath = null;
        }
        window.Activate();
        if (!string.IsNullOrWhiteSpace(pendingRedirected)
            && !string.Equals(pendingRedirected, initialFile, StringComparison.OrdinalIgnoreCase))
        {
            window.HandleRedirectedActivation(pendingRedirected);
        }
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
            if (ExtractSongPathFromActivationArgs(activated) is { } fromActivation)
            {
                return fromActivation;
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException or TypeInitializationException)
        {
            AppLog.Warn(LogCategory, "Could not inspect AppInstance activation arguments during launch.", ex);
        }

        return TryExtractSupportedSongPathFromCommandLine(args?.Arguments);
    }

    private static string? ExtractSongPathFromActivationArgs(AppActivationArguments? activated)
    {
        if (activated is null)
        {
            return null;
        }
        if (activated is { Kind: ExtendedActivationKind.File, Data: IFileActivatedEventArgs { Files: { } files } })
        {
            for (int i = 0; i < files.Count; i++)
            {
                if (files[i] is IStorageItem item && IsSupportedSongPath(item.Path))
                {
                    return item.Path;
                }
            }
        }
        if (activated is { Kind: ExtendedActivationKind.Launch, Data: ILaunchActivatedEventArgs launchArgs })
        {
            return TryExtractSupportedSongPathFromCommandLine(launchArgs.Arguments);
        }
        return null;
    }
}
