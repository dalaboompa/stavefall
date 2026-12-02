using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Stavefall.App.Diagnostics;
using Stavefall.App.ViewModels;

namespace Stavefall.App;

/// <summary>Avalonia application class configuring Fluent styling and the desktop main window.</summary>
public partial class App : Application
{
    /// <summary>Loads the XAML application resources and styles.</summary>
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    /// <summary>Creates and assigns the main window when running with a classic desktop lifetime.</summary>
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            AppDiagnostics.AttachUiThreadHandler();
            MainViewModel viewModel = MainViewModel.CreateForDesktopStartup();
            AppDiagnostics.SetPersistenceFlushCallback(viewModel.FlushPersistence);
            desktop.MainWindow = new MainWindow { DataContext = viewModel };
#if STAVEFALL_BENCHMARK_HOOK
            BenchmarkHook.RecordInitCompleted();
#endif
        }
        base.OnFrameworkInitializationCompleted();
    }
}
