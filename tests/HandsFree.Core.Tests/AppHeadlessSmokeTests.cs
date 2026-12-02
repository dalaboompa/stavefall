using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using HandsFree.App;
using HandsFree.App.ViewModels;
using Xunit;

namespace HandsFree.Core.Tests;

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
            Assert.Contains("HandsFree", window.Title);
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
