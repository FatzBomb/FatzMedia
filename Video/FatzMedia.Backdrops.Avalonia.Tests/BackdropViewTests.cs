using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;

using static FatzMedia.Backdrops.Avalonia.Tests.Headless;

namespace FatzMedia.Backdrops.Avalonia.Tests;

/// <summary>The view in a headless window: loading files, drawing on the render thread, live changes and failures.</summary>
public sealed class BackdropViewTests
{
    [AvaloniaFact]
    public void ABackdrop_IsDrawnOnTheRenderThread_FillingTheView()
    {
        var view = new BackdropView { Backdrop = Shaders.SplitBackdrop(Colors.Red, Colors.Blue) };
        var window = Show(view, 200, 100);

        using var frame = Capture(window);
        using var framebuffer = frame.Lock();
        Assert.Equal((0, 0, 255, 255), ReadPixel(framebuffer, 20, 50));
        Assert.Equal((255, 0, 0, 255), ReadPixel(framebuffer, 180, 50));
        window.Close();
    }

    [AvaloniaFact]
    public void ChangingTheBackdrop_ChangesThePicture()
    {
        var view = new BackdropView { Backdrop = Shaders.SolidBackdrop(Colors.Red) };
        var window = Show(view, 100, 100);
        using (var before = Capture(window))
        using (var framebuffer = before.Lock())
            Assert.Equal((0, 0, 255, 255), ReadPixel(framebuffer, 50, 50));

        view.Backdrop = view.Backdrop.WithColour("tint", Colors.Lime);

        using var after = Capture(window);
        using var changed = after.Lock();
        Assert.Equal((0, 255, 0, 255), ReadPixel(changed, 50, 50));
        window.Close();
    }

    [AvaloniaFact]
    public void AFile_LoadsAndShows()
    {
        var folder = Scratch.Folder();
        try
        {
            var path = Path.Combine(folder.FullName, "blue.backdrop");
            BackdropFile.Save(Shaders.SolidBackdrop(Colors.Blue), path);
            var view = new BackdropView();
            var window = Show(view, 100, 100);
            var loaded = 0;
            view.BackdropLoaded += (_, _) => loaded++;

            Assert.True(Wait(view.LoadAsync(path)));

            Assert.Equal(1, loaded);
            Assert.Equal(path, view.Source);
            Assert.Equal("Solid", view.Backdrop?.Name);
            Assert.NotNull(view.Renderer);
            using var frame = Capture(window);
            using var framebuffer = frame.Lock();
            Assert.Equal((255, 0, 0, 255), ReadPixel(framebuffer, 50, 50));
            window.Close();
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public void AMissingFile_RaisesBackdropFailed_AndShowsNothing()
    {
        var view = new BackdropView { Backdrop = Shaders.SolidBackdrop(Colors.Red) };
        var window = Show(view, 100, 100);
        BackdropFailedEventArgs? failure = null;
        view.BackdropFailed += (_, e) => failure = e;

        Assert.False(Wait(view.LoadAsync(Path.Combine(AppContext.BaseDirectory, "no-such-backdrop.backdrop"))));

        Assert.NotNull(failure);
        Assert.IsType<FileNotFoundException>(failure.Error);
        Assert.Null(view.Backdrop);
        Assert.Null(view.Renderer);
        window.Close();
    }

    [AvaloniaFact]
    public void ABackdropThatCannotBeDrawn_ShowsItsFirstColour_AndItsProblems()
    {
        var view = new BackdropView { Backdrop = Shaders.SolidBackdrop(Colors.Blue) with { Shader = "broken" } };
        var window = Show(view, 100, 100);

        Assert.Single(view.Problems);
        using var frame = Capture(window);
        using var framebuffer = frame.Lock();
        Assert.Equal((255, 0, 0, 255), ReadPixel(framebuffer, 50, 50));
        window.Close();
    }

    [AvaloniaFact]
    public void LeavingTheWindow_ReleasesTheRenderer_AndComingBackMakesItAgain()
    {
        var view = new BackdropView { Backdrop = Shaders.SolidBackdrop(Colors.Red) };
        var host = new Panel { Children = { view } };
        var window = Show(host, 100, 100);
        Assert.NotNull(view.Renderer);

        host.Children.Remove(view);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(view.Renderer);

        host.Children.Add(view);
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(view.Renderer);
        window.Close();
    }
}
