using System.IO.Compression;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace FatzMedia.Motion.Avalonia.Tests;

/// <summary>Loading and drawing real animations with the Lottie player (Skia's Skottie), offscreen.</summary>
public sealed class MotionAnimationTests : IDisposable
{
    readonly string _folder = Path.Combine(Path.GetTempPath(), "FatzMedia.Motion.Tests", Guid.NewGuid().ToString("N"));

    public MotionAnimationTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // A file still held open by a failed test: the temp folder is cleaned up later.
        }
    }

    [Fact]
    public void AJsonFile_LoadsWithItsLengthAndSize()
    {
        using var animation = MotionAnimation.Load(Samples.MovingBox);

        Assert.Equal(TimeSpan.FromSeconds(2), animation.Duration);
        Assert.Equal(30, animation.FrameRate);
        Assert.Equal(200, animation.Width);
        Assert.Equal(100, animation.Height);
        Assert.Equal(Path.GetFullPath(Samples.MovingBox), animation.SourcePath);
        Assert.Empty(animation.TextKeys);
    }

    [Fact]
    public void TextKeys_AreTheFilesOwn_NotTheSwappedOnes()
    {
        using var animation = MotionAnimation.Load(Samples.CorrectBurst, new Dictionary<string, string> { ["Team"] = "Team Awesome" });

        Assert.Equal(["Team", "{Team}", "Word"], animation.TextKeys);
    }

    [Fact]
    public void Render_DrawsTheAnimationAtTheGivenTime()
    {
        using var animation = MotionAnimation.Load(Samples.MovingBox);

        using (var start = Draw(animation, TimeSpan.Zero))
        {
            Assert.Equal(SKColors.Red, start.GetPixel(25, 50));
            // See-through where the animation draws nothing.
            Assert.Equal(0, start.GetPixel(175, 50).Alpha);
        }

        using (var middle = Draw(animation, TimeSpan.FromSeconds(1)))
        {
            Assert.Equal(SKColors.Red, middle.GetPixel(100, 50));
            Assert.Equal(0, middle.GetPixel(25, 50).Alpha);
        }

        // At (or past) the end the last picture stays up.
        using var end = Draw(animation, TimeSpan.FromSeconds(5));
        Assert.Equal(SKColors.Red, end.GetPixel(174, 50));
    }

    [Fact]
    public void Render_ScalesToTheTarget()
    {
        using var animation = MotionAnimation.Load(Samples.MovingBox);
        using var bitmap = NewBitmap(400, 200);
        using (var canvas = new SKCanvas(bitmap))
            animation.Render(canvas, new SKRect(0, 0, 400, 200), TimeSpan.Zero);

        // The 40x40 square at (25, 50) is now 80x80 at (50, 100).
        Assert.Equal(SKColors.Red, bitmap.GetPixel(50, 100));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(85, 135));
        Assert.Equal(0, bitmap.GetPixel(95, 100).Alpha);
    }

    [Fact]
    public void ADisposedAnimation_DrawsNothing()
    {
        var animation = MotionAnimation.Load(Samples.MovingBox);
        animation.Dispose();
        animation.Dispose();

        using var bitmap = Draw(animation, TimeSpan.Zero);
        Assert.Equal(0, bitmap.GetPixel(25, 50).Alpha);
    }

    [Fact]
    public void PicturesBesideAJsonFile_AreDrawn()
    {
        File.WriteAllBytes(Path.Combine(_folder, "dot.png"), BluePng());
        var path = Path.Combine(_folder, "with-picture.json");
        File.WriteAllText(path, WithPicture(folder: "", file: "dot.png").ToJsonString());

        using var animation = MotionAnimation.Load(path);
        using var bitmap = Draw(animation, TimeSpan.Zero);

        Assert.Equal(SKColors.Blue, bitmap.GetPixel(155, 25));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(25, 50));
    }

    [Theory]
    [InlineData("animations/", "images/", true)] // dotLottie 1
    [InlineData("a/", "i/", true)] // dotLottie 2
    [InlineData("animations/", "images/", false)] // no manifest: the first animation in the zip
    public void ADotLottieFile_PlaysItsFirstAnimationWithThePicturesInside(string animations, string images, bool manifest)
    {
        var path = Path.Combine(_folder, "packed.lottie");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            if (manifest)
                Write(zip, "manifest.json", """{"version":"1","animations":[{"id":"main"}]}""");
            Write(zip, animations + "main.json", WithPicture(folder: "/" + images, file: "dot.png").ToJsonString());
            using var picture = zip.CreateEntry(images + "dot.png").Open();
            picture.Write(BluePng());
        }

        using var animation = MotionAnimation.Load(path);
        using var bitmap = Draw(animation, TimeSpan.Zero);

        Assert.Equal(SKColors.Blue, bitmap.GetPixel(155, 25));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(25, 50));
    }

    [Fact]
    public void BrokenFiles_AreInvalidData()
    {
        var notJson = Path.Combine(_folder, "broken.json");
        File.WriteAllText(notJson, "{ not json");
        Assert.Throws<InvalidDataException>(() => MotionAnimation.Load(notJson));

        var notLottie = Path.Combine(_folder, "other.json");
        File.WriteAllText(notLottie, """{"hello":"world"}""");
        Assert.Throws<InvalidDataException>(() => MotionAnimation.Load(notLottie));

        var emptyZip = Path.Combine(_folder, "empty.lottie");
        using (ZipFile.Open(emptyZip, ZipArchiveMode.Create))
        {
        }

        Assert.Throws<InvalidDataException>(() => MotionAnimation.Load(emptyZip));
        Assert.Throws<FileNotFoundException>(() => MotionAnimation.Load(Path.Combine(_folder, "missing.json")));
    }

    [Theory]
    [InlineData("category-panels.json", 3.0, 1920, 1080)]
    [InlineData("correct-burst.json", 2.0, 1920, 1080)]
    [InlineData("pulse-loop.json", 1.5, 400, 400)]
    public void TheSamples_LoadAndDrawSomething(string file, double seconds, double width, double height)
    {
        using var animation = MotionAnimation.Load(Samples.Path(file), new Dictionary<string, string> { ["Team"] = "Team Awesome", ["Cat1"] = "Movies" });

        Assert.Equal(TimeSpan.FromSeconds(seconds), animation.Duration);
        Assert.Equal((width, height), (animation.Width, animation.Height));
        using var bitmap = NewBitmap(480, 270);
        using (var canvas = new SKCanvas(bitmap))
            animation.Render(canvas, new SKRect(0, 0, 480, 270), TimeSpan.FromSeconds(seconds / 2));
        Assert.Contains(bitmap.Pixels, pixel => pixel.Alpha > 0);
    }

    [Fact]
    public void SwappedText_IsDrawn()
    {
        // Text needs the font the sample names (Arial): Windows has it, a bare Linux machine may not.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Needs the Arial font (Windows).");

        using var empty = MotionAnimation.Load(Samples.CorrectBurst, new Dictionary<string, string> { ["Team"] = string.Empty });
        using var shortName = MotionAnimation.Load(Samples.CorrectBurst, new Dictionary<string, string> { ["Team"] = "Ann" });
        using var longName = MotionAnimation.Load(Samples.CorrectBurst, new Dictionary<string, string> { ["Team"] = "The Quizzly Bears" });

        var time = TimeSpan.FromSeconds(1.5);
        using var a = Draw(empty, time, 960, 540);
        using var b = Draw(shortName, time, 960, 540);
        using var c = Draw(longName, time, 960, 540);
        Assert.NotEqual(Count(a), Count(b));
        Assert.True(Count(c) > Count(b), "a longer name should cover more of the screen");

        static int Count(SKBitmap bitmap) => bitmap.Pixels.Count(pixel => pixel.Alpha > 0);
    }

    static SKBitmap Draw(MotionAnimation animation, TimeSpan time, int width = 200, int height = 100)
    {
        var bitmap = NewBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        animation.Render(canvas, new SKRect(0, 0, width, height), time);
        return bitmap;
    }

    static SKBitmap NewBitmap(int width, int height)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        bitmap.Erase(SKColors.Transparent);
        return bitmap;
    }

    // The moving box sample plus a 10x10 picture with its top-left corner at (150, 20).
    static JsonObject WithPicture(string folder, string file)
    {
        var root = JsonNode.Parse(File.ReadAllText(Samples.MovingBox))!.AsObject();
        root["assets"] = new JsonArray(new JsonObject { ["id"] = "dot", ["w"] = 10, ["h"] = 10, ["u"] = folder, ["p"] = file, ["e"] = 0 });
        var picture = new JsonObject
        {
            ["ty"] = 2,
            ["ind"] = 2,
            ["nm"] = "Picture",
            ["refId"] = "dot",
            ["ip"] = 0,
            ["op"] = 60,
            ["st"] = 0,
            ["ks"] = JsonNode.Parse("""{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[150,20,0]},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]}}"""),
        };
        root["layers"]!.AsArray().Add(picture);
        return root;
    }

    static byte[] BluePng()
    {
        using var bitmap = new SKBitmap(10, 10);
        bitmap.Erase(SKColors.Blue);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    static void Write(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(text);
    }
}
