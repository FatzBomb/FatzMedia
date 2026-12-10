using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace FatzMedia.Motion.Avalonia.Tests;

/// <summary>The view in a headless window: loading, the transport, drawing on the render thread and the end of a play.</summary>
public sealed class MotionViewTests
{
    [AvaloniaFact]
    public void Load_StartsPlaying()
    {
        var view = new MotionView();
        var window = Show(view, 200, 100);
        var loaded = 0;
        view.AnimationLoaded += (_, _) => loaded++;

        Assert.True(Wait(view.LoadAsync(Samples.MovingBox)));

        Assert.Equal(1, loaded);
        Assert.Equal(Samples.MovingBox, view.Source);
        Assert.NotNull(view.Animation);
        Assert.Equal(TimeSpan.FromSeconds(2), view.Duration);
        Assert.True(view.IsPlaying);
        window.Close();
    }

    [AvaloniaFact]
    public void Transport_PausesSeeksAndStops()
    {
        var view = new MotionView { AutoPlay = false };
        var window = Show(view, 200, 100);
        Assert.True(Wait(view.LoadAsync(Samples.MovingBox)));
        Assert.False(view.IsPlaying);

        view.Seek(TimeSpan.FromSeconds(9));
        Assert.Equal(view.Duration, view.Position);
        view.Seek(TimeSpan.FromSeconds(-1));
        Assert.Equal(TimeSpan.Zero, view.Position);

        view.Play();
        Assert.True(view.IsPlaying);
        view.Pause();
        Assert.False(view.IsPlaying);
        var paused = view.Position;
        Thread.Sleep(20);
        Assert.Equal(paused, view.Position);

        view.Stop();
        Assert.False(view.IsPlaying);
        Assert.Equal(TimeSpan.Zero, view.Position);
        window.Close();
    }

    [AvaloniaFact]
    public void ThePicture_IsDrawnOnTheRenderThread_WithASeeThroughBackground()
    {
        var view = new MotionView { AutoPlay = false };
        // A blue "video" behind the animation: it must show through where the animation draws nothing.
        var window = Show(new Panel { Background = Brushes.Blue, Children = { view } }, 200, 100);
        Assert.True(Wait(view.LoadAsync(Samples.MovingBox)));
        view.Seek(TimeSpan.FromSeconds(1));

        using var frame = Capture(window);
        using var framebuffer = frame.Lock();
        Assert.Equal((0, 0, 255, 255), ReadPixel(framebuffer, 100, 50));
        Assert.Equal((255, 0, 0, 255), ReadPixel(framebuffer, 25, 50));
        window.Close();
    }

    [AvaloniaFact]
    public void APlay_EndsWithFinished_AndHoldsItsLastPicture()
    {
        // 2 s at 100x speed: about 20 ms of render-thread time.
        var view = new MotionView { PlaybackRate = 100 };
        var window = Show(view, 200, 100);
        var finished = 0;
        view.Finished += (_, _) => finished++;
        Assert.True(Wait(view.LoadAsync(Samples.MovingBox)));

        Until(() => finished == 1);

        Assert.False(view.IsPlaying);
        Assert.Equal(view.Duration, view.Position);
        // Play again from the start.
        view.Play();
        Assert.True(view.IsPlaying);
        Assert.True(view.Position < view.Duration);
        window.Close();
    }

    [AvaloniaFact]
    public void Looping_NeverFinishes()
    {
        var view = new MotionView { PlaybackRate = 100, IsLooping = true };
        var window = Show(view, 200, 100);
        var finished = 0;
        view.Finished += (_, _) => finished++;
        Assert.True(Wait(view.LoadAsync(Samples.MovingBox)));

        var deadline = DateTime.UtcNow.AddMilliseconds(200);
        while (DateTime.UtcNow < deadline)
            Tick();

        Assert.Equal(0, finished);
        Assert.True(view.IsPlaying);
        window.Close();
    }

    [AvaloniaFact]
    public void AMissingFile_RaisesAnimationFailed_AndShowsNothing()
    {
        var view = new MotionView();
        var window = Show(view, 200, 100);
        Assert.True(Wait(view.LoadAsync(Samples.MovingBox)));
        MotionFailedEventArgs? failure = null;
        view.AnimationFailed += (_, e) => failure = e;

        Assert.False(Wait(view.LoadAsync(Samples.Path("missing.json"))));

        Assert.NotNull(failure);
        Assert.IsType<FileNotFoundException>(failure.Error);
        Assert.Null(view.Animation);
        Assert.False(view.IsPlaying);
        window.Close();
    }

    [AvaloniaFact]
    public void ANewerLoad_WinsOverAnOlderOne()
    {
        var view = new MotionView();
        var window = Show(view, 200, 100);

        var older = view.LoadAsync(Samples.CategoryPanels);
        var newer = view.LoadAsync(Samples.MovingBox);

        Assert.True(Wait(newer));
        Assert.False(Wait(older));
        Assert.Equal(TimeSpan.FromSeconds(2), view.Duration);
        window.Close();
    }

    [AvaloniaFact]
    public void SettingSource_Loads_AndLeavingTheWindowReleases_ThenComingBackReloads()
    {
        var view = new MotionView { Source = Samples.MovingBox };
        var host = new Panel();
        var window = Show(host, 200, 100);
        host.Children.Add(view);
        Until(() => view.Animation is not null);
        var first = view.Animation;

        host.Children.Remove(view);
        Assert.Null(view.Animation);
        Assert.Equal(Samples.MovingBox, view.Source);

        host.Children.Add(view);
        Until(() => view.Animation is not null);
        Assert.NotSame(first, view.Animation);

        view.Unload();
        Assert.Null(view.Animation);
        Assert.Null(view.Source);
        window.Close();
    }

    static Window Show(Control content, double width, double height)
    {
        var window = new Window { Width = width, Height = height, Content = content };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    static bool Wait(Task<bool> task)
    {
        Until(() => task.IsCompleted);
        return task.GetAwaiter().GetResult();
    }

    // Ticks the (manual) headless render timer and runs UI jobs until done holds; fails after five seconds.
    static void Until(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            Tick();
        }

        Dispatcher.UIThread.RunJobs();
    }

    static void Tick()
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(2);
    }

    static WriteableBitmap Capture(Window window)
    {
        Tick();
        var bitmap = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame was rendered.");
        var copy = new WriteableBitmap(bitmap.PixelSize, bitmap.Dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var framebuffer = copy.Lock())
            bitmap.CopyPixels(framebuffer);
        return copy;
    }

    // (B, G, R, A)
    static unsafe (int B, int G, int R, int A) ReadPixel(ILockedFramebuffer framebuffer, int x, int y)
    {
        var row = (byte*)framebuffer.Address + (y * framebuffer.RowBytes) + (x * 4);
        return framebuffer.Format == PixelFormat.Rgba8888
            ? (row[2], row[1], row[0], row[3])
            : (row[0], row[1], row[2], row[3]);
    }
}
