using Avalonia;
using Avalonia.Headless;
using Stavefall.App;

[assembly: AvaloniaTestApplication(typeof(Stavefall.E2E.Tests.E2ETestAppBuilder))]

namespace Stavefall.E2E.Tests;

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
