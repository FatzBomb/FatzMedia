using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using FatzMedia.Backgrounds;
using SkiaSharp;
using static FatzMedia.Backdrops.Avalonia.Tests.Headless;

namespace FatzMedia.Backdrops.Avalonia.Tests;

/// <summary>A background in a headless window: each kind drawn, the colour controls, layers, and what cannot be shown.</summary>
public sealed class BackgroundViewTests
{
    [AvaloniaFact]
    public void AColour_FillsTheView_WithItsColourControls()
    {
        var view = new BackgroundView { Background = Background.Colour("#C86400") };
        var window = Show(view, 100, 100);
        Wait(view.Loading);
        Assert.Equal((0, 100, 200, 255), Pixel(window, 50, 50));

        view.Background = view.Background with { Adjust = new ColourAdjust(Brightness: 50) };
        Wait(view.Loading);

        Assert.Equal((0, 50, 100, 255), Pixel(window, 50, 50));
        Assert.Empty(view.Problems);
        window.Close();
    }

    [AvaloniaFact]
    public void APicture_FillsTheView_CroppedNotStretched()
    {
        var folder = Scratch.Folder();
        try
        {
            // 300 x 100: red, green, blue thirds. In a square view the middle third fills it.
            var file = Path.Combine(folder.FullName, "thirds.png");
            WriteThirds(file);
            var view = new BackgroundView { ResolvePath = name => Path.Combine(folder.FullName, name), Background = Background.Picture("thirds.png") };
            var window = Show(view, 100, 100);
            Wait(view.Loading);

            Assert.Equal((0, 255, 0, 255), Pixel(window, 5, 50));
            Assert.Equal((0, 255, 0, 255), Pixel(window, 95, 50));
            window.Close();
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [AvaloniaFact]
    public void ABackdrop_IsDrawnWithTheBackgroundsOwnSettings()
    {
        var folder = Scratch.Folder();
        try
        {
            BackdropFile.Save(Shaders.SplitBackdrop(Colors.Red, Colors.Blue), Path.Combine(folder.FullName, "split.backdrop"));
            var background = Background.Drawn(Path.Combine(folder.FullName, "split.backdrop")) with
            {
                Backdrop = new BackdropSettings { Colours = new Dictionary<string, string> { ["right"] = "#00FF00" } },
            };
            var view = new BackgroundView { Background = background };
            var window = Show(view, 200, 100);
            Wait(view.Loading);

            Assert.Equal((0, 0, 255, 255), Pixel(window, 20, 50));
            Assert.Equal((0, 255, 0, 255), Pixel(window, 180, 50));
            Assert.Equal(Colors.Blue, BackdropFile.Load(Path.Combine(folder.FullName, "split.backdrop")).Colours[1].Value);   // the file is not changed
            window.Close();
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [AvaloniaFact]
    public void Layers_AreDrawnBottomFirst_ThroughEachOthersOpacity()
    {
        var view = new BackgroundView
        {
            Background = Background.Layered(Background.Colour("#000000"), Background.Colour("#FFFFFF") with { Opacity = 0.5 }),
        };
        var window = Show(view, 100, 100);
        Wait(view.Loading);

        var (b, g, r, a) = Pixel(window, 50, 50);
        Assert.InRange(r, 126, 129);
        Assert.Equal((r, r, 255), (g, b, a));
        window.Close();
    }

    [AvaloniaFact]
    public void Layers_FadeAsOnePicture()
    {
        // Black under white, the whole at half: only the white shows, at half (not the black through it).
        var view = new BackgroundView
        {
            Background = Background.Layered(Background.Colour("#000000"), Background.Colour("#FFFFFF")) with { Opacity = 0.5 },
        };
        var window = Show(new Panel { Background = Brushes.Black, Children = { view } }, 100, 100);
        Wait(view.Loading);

        var (b, g, r, _) = Pixel(window, 50, 50);
        Assert.InRange(r, 126, 129);
        Assert.Equal((r, r), (g, b));
        window.Close();
    }

    [AvaloniaFact]
    public void AnUnexpectedFailure_ShowsNothing_AndSaysWhy()
    {
        var view = new BackgroundView
        {
            ResolvePath = _ => throw new InvalidOperationException("no theme folder"),
            Background = Background.Colour("#FF0000"),
        };
        var window = Show(view, 100, 100);
        Wait(view.Loading);
        view.Background = Background.Picture("sky.png");
        Wait(view.Loading);

        Assert.Contains(view.Problems, p => p.Contains("no theme folder", StringComparison.Ordinal));
        Assert.NotEqual((0, 0, 255, 255), Pixel(window, 50, 50));
        window.Close();
    }

    [AvaloniaFact]
    public void AMissingFile_IsLeftOut_AndSaysWhy()
    {
        var view = new BackgroundView
        {
            Background = Background.Layered(Background.Colour("#0000FF"), Background.Picture(Path.Combine(AppContext.BaseDirectory, "no-such-picture.png"))),
        };
        var window = Show(view, 100, 100);
        Wait(view.Loading);

        Assert.Equal((255, 0, 0, 255), Pixel(window, 50, 50));
        Assert.Contains(view.Problems, p => p.Contains("no-such-picture.png", StringComparison.Ordinal));
        window.Close();
    }

    [AvaloniaFact]
    public void AVideo_DrawsNothing_TheAppPlaysIt()
    {
        var view = new BackgroundView();
        var window = Show(view, 100, 100);
        var empty = Pixel(window, 50, 50);

        view.Background = Background.Video("loop.mp4");
        Wait(view.Loading);

        Assert.Empty(view.Problems);
        Assert.Equal(empty, Pixel(window, 50, 50));
        window.Close();
    }

    static (int B, int G, int R, int A) Pixel(Window window, int x, int y)
    {
        using var frame = Capture(window);
        using var framebuffer = frame.Lock();
        return ReadPixel(framebuffer, x, y);
    }

    static void WriteThirds(string file)
    {
        using var bitmap = new SKBitmap(300, 100);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var paint = new SKPaint();
            SKColor[] colours = [SKColors.Red, SKColors.Lime, SKColors.Blue];
            for (var i = 0; i < 3; i++)
            {
                paint.Color = colours[i];
                canvas.DrawRect(new SKRect(i * 100, 0, (i + 1) * 100, 100), paint);
            }
        }

        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(file);
        data.SaveTo(stream);
    }
}
