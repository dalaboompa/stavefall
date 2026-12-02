using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Stavefall.App;
using Stavefall.App.ViewModels;
using Xunit;

namespace Stavefall.Core.Tests;

public class AppHeadlessSmokeTests
{
    [AvaloniaFact]
    public void MainWindow_InitializesAndRendersWithMainViewModel()
    {
        var vm = new MainViewModel();
        var window = new MainWindow
        {
            DataContext = vm
        };

        window.Show();
        try
        {
            Assert.Contains("Stavefall", window.Title);
            Assert.Same(vm, window.DataContext);
            Assert.Contains("WinMM", vm.StatusText);
            Assert.NotNull(window.CaptureRenderedFrame());
        }
        finally
        {
            window.Close();
        }
    }
}
