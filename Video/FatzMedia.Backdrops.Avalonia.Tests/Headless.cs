using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace FatzMedia.Backdrops.Avalonia.Tests;

/// <summary>Showing a view in a headless window, running its render thread on, and reading the frame drawn.</summary>
static class Headless
{
    public static Window Show(Control content, double width, double height)
    {
        var window = new Window { Width = width, Height = height, Content = content };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    public static void Wait(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!task.IsCompleted)
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            Tick();
        }

        Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
    }

    public static bool Wait(Task<bool> task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!task.IsCompleted)
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            Tick();
        }

        Dispatcher.UIThread.RunJobs();
        return task.GetAwaiter().GetResult();
    }

    public static void Tick()
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(2);
    }

    public static WriteableBitmap Capture(Window window)
    {
        Tick();
        var bitmap = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame was rendered.");
        var copy = new WriteableBitmap(bitmap.PixelSize, bitmap.Dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var framebuffer = copy.Lock())
            bitmap.CopyPixels(framebuffer);
        return copy;
    }

    // (B, G, R, A)
    public static unsafe (int B, int G, int R, int A) ReadPixel(ILockedFramebuffer framebuffer, int x, int y)
    {
        var row = (byte*)framebuffer.Address + (y * framebuffer.RowBytes) + (x * 4);
        return framebuffer.Format == PixelFormat.Rgba8888
            ? (row[2], row[1], row[0], row[3])
            : (row[0], row[1], row[2], row[3]);
    }
}
