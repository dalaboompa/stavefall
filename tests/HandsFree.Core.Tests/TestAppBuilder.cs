using Avalonia;
using Avalonia.Headless;
using HandsFree.App;

[assembly: AvaloniaTestApplication(typeof(HandsFree.Core.Tests.TestAppBuilder))]

namespace HandsFree.Core.Tests;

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
