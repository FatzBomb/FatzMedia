using Avalonia.Media;
using FatzMedia.Backgrounds;

namespace FatzMedia.Backdrops.Avalonia.Tests;

/// <summary>The background description (FatzMedia.Backgrounds): its JSON, its checks, the colour controls and a backdrop's own settings.</summary>
public sealed class BackgroundTests
{
    [Fact]
    public void Json_WritesOnlyWhatIsSet_WithTheKindInWords()
    {
        var background = Background.Drawn("Blue stage curtain.backdrop") with
        {
            Adjust = new ColourAdjust(-24, 100, 85),
            Backdrop = new BackdropSettings { Speed = 0.5, Colours = new Dictionary<string, string> { ["mid"] = "#990000" } },
        };

        var json = BackgroundJson.Write(background);

        Assert.Equal(
            """{"kind":"backdrop","source":"Blue stage curtain.backdrop","adjust":{"hue":-24,"saturation":100,"brightness":85},"backdrop":{"speed":0.5,"colours":{"mid":"#990000"},"numbers":{}}}""",
            json);
        Assert.Equal(background, BackgroundJson.Read(json));
        Assert.Equal("""{"kind":"colour","source":"#102030"}""", BackgroundJson.Write(Background.Colour("#102030") with { Adjust = ColourAdjust.None }));
    }

    [Fact]
    public void Json_LayersKeepTheirOrderAndOpacity()
    {
        var background = Background.Layered(Background.Picture("sky.png"), Background.Drawn("stars.backdrop") with { Opacity = 0.5 });

        var read = BackgroundJson.Read(BackgroundJson.Write(background));

        Assert.Equal(background, read);
        Assert.DoesNotContain("\"source\":\"\"", BackgroundJson.Write(background), StringComparison.Ordinal);
        Assert.Equal(["sky.png", "stars.backdrop"], read.Layers!.Select(l => l.Source));
        Assert.Equal(0.5, read.Layers![1].Opacity);
        Assert.Equal(1, read.Layers![0].Opacity);
        Assert.False(read.HasVideo);
        Assert.True(Background.Video("loop.mp4").HasVideo);
    }

    [Theory]
    [InlineData("""{"kind":"sparkles","source":"x"}""", "not a background")]
    [InlineData("""{"kind":"colour","source":"blue"}""", "not a colour code")]
    [InlineData("""{"kind":"picture"}""", "names no file")]
    [InlineData("""{"kind":"layers"}""", "has no layers")]
    [InlineData("""{"kind":"layers","layers":[{"kind":"video","source":"a.mp4"}]}""", "A video cannot be a layer")]
    [InlineData("""{"kind":"layers","layers":[{"kind":"layers","layers":[{"kind":"colour","source":"#000000"}]}]}""", "cannot hold layers")]
    [InlineData("""{"kind":"colour","source":"#000000","adjust":{"hue":400}}""", "out of range")]
    [InlineData("""{"kind":"colour","source":"#000000","opacity":2}""", "opacity outside")]
    [InlineData("""{"kind":"picture","source":"a.png","backdrop":{"speed":2}}""", "not a backdrop")]
    [InlineData("""{"kind":"backdrop","source":"a.backdrop","backdrop":{"speed":11}}""", "speed outside")]
    [InlineData("""{"kind":"backdrop","source":"a.backdrop","backdrop":{"colours":{"mid":"red"}}}""", "not a colour code")]
    [InlineData("not json", "not a background")]
    public void Read_RefusesWhatIsNotAWholeBackground_SayingWhy(string json, string why)
    {
        var e = Assert.Throws<InvalidDataException>(() => BackgroundJson.Read(json));
        Assert.Contains(why, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ColourControls_AsMade_ChangeNothing()
    {
        Assert.True(ColourAdjust.None.IsNone);
        Assert.Equal((10, 200, 30), ColourAdjust.None.Apply(10, 200, 30));
        Assert.Equal([1f, 0, 0, 0, 0, 0, 1f, 0, 0, 0, 0, 0, 1f, 0, 0, 0, 0, 0, 1, 0], ColourAdjust.None.ToColorMatrix().Select(v => MathF.Round(v, 5)));
    }

    [Fact]
    public void ColourControls_SaturationGreysAndBrightnessDarkens()
    {
        var (r, g, b) = new ColourAdjust(Saturation: 0).Apply(255, 0, 0);
        Assert.Equal(r, g);
        Assert.Equal(g, b);
        Assert.Equal((128, 64, 0), new ColourAdjust(Brightness: 50).Apply(255, 128, 0));
        Assert.Equal((255, 255, 255), new ColourAdjust(Brightness: 200).Apply(200, 200, 200));
        Assert.Equal(1.5, new ColourAdjust(Saturation: 150).SaturationFactor);
        Assert.Equal(0.85, new ColourAdjust(Brightness: 85).BrightnessFactor);
    }

    [Fact]
    public void ColourControls_HueTurnsRedTowardsGreenAndBlue()
    {
        var green = new ColourAdjust(Hue: 120).Apply(255, 0, 0);
        Assert.True(green.Green > green.Red && green.Green > green.Blue, $"120 degrees gave {green}");
        var blue = new ColourAdjust(Hue: -120).Apply(255, 0, 0);
        Assert.True(blue.Blue > blue.Red && blue.Blue > blue.Green, $"-120 degrees gave {blue}");
        Assert.Equal(new ColourAdjust(180, 0, 200), new ColourAdjust(500, -5, 900).Clamped());
    }

    [Theory]
    [InlineData("#00ff7F", true)]
    [InlineData(" #102030 ", true)]
    [InlineData("#1F8", false)]
    [InlineData("102030", false)]
    [InlineData("#GG0000", false)]
    [InlineData(null, false)]
    public void ColourCodes_AreHashAndSixHexDigits(string? code, bool valid) => Assert.Equal(valid, ColourCode.TryParse(code, out _));

    [Fact]
    public void ColourCodes_RoundTrip()
    {
        Assert.True(ColourCode.TryParse("#00ff7F", out var c));
        Assert.Equal("#00FF7F", ColourCode.Format(c.Red, c.Green, c.Blue));
    }

    [Fact]
    public void BackdropSettings_ArePutOnTheBackdrop_AndWorkedOutFromAnEditedOne()
    {
        var file = Shaders.SplitBackdrop(Colors.Red, Colors.Blue);
        var edited = file.WithColour("right", Colors.Lime) with { Speed = 2 };

        var settings = BackdropChanges.Between(file, edited);

        Assert.Equal(2, settings.Speed);
        Assert.Equal(new Dictionary<string, string> { ["right"] = "#00FF00" }, settings.Colours);
        Assert.Empty(settings.Numbers);
        Assert.Equal(edited, BackdropChanges.Apply(file, settings));
        Assert.True(BackdropChanges.Between(file, file).IsEmpty);
        Assert.Same(file, BackdropChanges.Apply(file, null));
        Assert.Equal(file, BackdropChanges.Apply(file, new BackdropSettings { Colours = new Dictionary<string, string> { ["nope"] = "#FFFFFF" } }));
    }
}
