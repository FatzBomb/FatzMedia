using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(FatzMedia.Motion.Avalonia.Tests.TestApp))]

namespace FatzMedia.Motion.Avalonia.Tests;

public sealed class TestApp : Application
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApp>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
