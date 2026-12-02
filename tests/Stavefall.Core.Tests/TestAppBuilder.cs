using Avalonia;
using Avalonia.Headless;
using Stavefall.App;

[assembly: AvaloniaTestApplication(typeof(Stavefall.Core.Tests.TestAppBuilder))]

namespace Stavefall.Core.Tests;

public class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
        => Program.BuildAvaloniaApp()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false
            });
}
