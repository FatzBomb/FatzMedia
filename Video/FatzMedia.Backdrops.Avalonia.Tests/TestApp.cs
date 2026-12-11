using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(FatzMedia.Backdrops.Avalonia.Tests.TestApp))]

namespace FatzMedia.Backdrops.Avalonia.Tests;

public sealed class TestApp : Application
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApp>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
