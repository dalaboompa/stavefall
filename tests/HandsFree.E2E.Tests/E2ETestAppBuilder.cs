using Avalonia;
using Avalonia.Headless;
using HandsFree.App;

[assembly: AvaloniaTestApplication(typeof(HandsFree.E2E.Tests.E2ETestAppBuilder))]

namespace HandsFree.E2E.Tests;

public sealed class E2ETestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
        => Program.BuildAvaloniaApp()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false
            });
}
