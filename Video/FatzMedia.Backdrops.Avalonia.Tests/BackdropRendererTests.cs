using Avalonia.Media;
using SkiaSharp;

namespace FatzMedia.Backdrops.Avalonia.Tests;

/// <summary>Drawing backdrops offscreen: settings into the shader, time, problems, and the stretch for wide screens.</summary>
public sealed class BackdropRendererTests
{
    [Fact]
    public void AColour_ReachesTheShader()
    {
        using var renderer = new BackdropRenderer(Shaders.SolidBackdrop(Color.FromRgb(255, 128, 0)));

        Assert.True(renderer.IsValid);
        Assert.Empty(renderer.Problems);
        Assert.Equal(new SKColor(255, 128, 0), Draw(renderer, 40, 20, 0).GetPixel(20, 10));
    }

    [Fact]
    public void TheSize_ReachesTheShader()
    {
        using var renderer = new BackdropRenderer(Shaders.SplitBackdrop(Colors.Red, Colors.Blue));
        using var bitmap = Draw(renderer, 40, 20, 0);

        Assert.Equal(SKColors.Red, bitmap.GetPixel(5, 10));
        Assert.Equal(SKColors.Blue, bitmap.GetPixel(35, 10));
    }

    [Fact]
    public void ANumber_ReachesTheShader()
    {
        var backdrop = new Backdrop { Name = "Level", Shader = Shaders.Level, Numbers = [new BackdropNumber("level", "Level", 1, 0, 1)] };
        using var renderer = new BackdropRenderer(backdrop);

        Assert.Equal(255, Draw(renderer, 4, 4, 0).GetPixel(2, 2).Red);
    }

    [Fact]
    public void Time_MovesThePicture_AndWrapsRoundAfterAnHour()
    {
        using var renderer = new BackdropRenderer(new Backdrop { Name = "Timed", Shader = Shaders.Timed });

        Assert.True(renderer.IsMoving);
        Assert.Equal(0, Draw(renderer, 4, 4, 0).GetPixel(2, 2).Red);
        Assert.InRange(Draw(renderer, 4, 4, 5).GetPixel(2, 2).Red, 126, 129);
        Assert.InRange(Draw(renderer, 4, 4, BackdropRenderer.TimeWrapSeconds + 5).GetPixel(2, 2).Red, 126, 129);
    }

    [Fact]
    public void ABackdropAtSpeedZero_OrWithoutTime_IsStill()
    {
        using var still = new BackdropRenderer(new Backdrop { Name = "Timed", Shader = Shaders.Timed, Speed = 0 });
        using var timeless = new BackdropRenderer(Shaders.SolidBackdrop(Colors.Red));

        Assert.False(still.IsMoving);
        Assert.False(timeless.IsMoving);
    }

    [Fact]
    public void AShaderThatDoesNotCompile_IsDrawnInItsFirstColour_AndSaysWhy()
    {
        var backdrop = Shaders.SolidBackdrop(Colors.Lime) with { Shader = "half4 main(float2 p) { return oops; }" };
        using var renderer = new BackdropRenderer(backdrop);

        Assert.False(renderer.IsValid);
        Assert.Contains("does not compile", Assert.Single(renderer.Problems), StringComparison.Ordinal);
        Assert.Equal(SKColors.Lime, Draw(renderer, 4, 4, 0).GetPixel(2, 2));
        Assert.Equal(renderer.Problems, BackdropRenderer.Validate(backdrop));
    }

    [Fact]
    public void SettingsThatDoNotFitTheShader_AreProblems()
    {
        var backdrop = new Backdrop
        {
            Name = "Misfit",
            Shader = "uniform float level; uniform half3 tint; uniform float unfed; half4 main(float2 p) { return half4(tint * level * unfed, 1); }",
            Colours = [new BackdropColour("level", "Level as a colour", Colors.Red), new BackdropColour("missing", "Missing", Colors.Red)],
            Numbers = [new BackdropNumber("tint", "Tint as a number", 1, 0, 1)],
        };

        var problems = BackdropRenderer.Validate(backdrop);

        Assert.Equal(4, problems.Count);
        Assert.Contains(problems, p => p.Contains("'level' must be a half3", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("'missing', which the shader does not have", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("'tint' must be a float", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("'unfed' has no value", StringComparison.Ordinal));
    }

    [Fact]
    public void AShaderWithNoColours_FallsBackToBlack()
    {
        using var renderer = new BackdropRenderer(new Backdrop { Name = "Broken", Shader = "nonsense" });

        Assert.Equal(SKColors.Black, Draw(renderer, 4, 4, 0).GetPixel(2, 2));
    }

    [Fact]
    public void AWideScreen_GetsThePictureWorkedOutSmaller_AndStretched()
    {
        using var renderer = new BackdropRenderer(Shaders.SplitBackdrop(Colors.Red, Colors.Blue) with { MaxDrawnWidth = 100 });
        using var surface = SKSurface.Create(new SKImageInfo(400, 100));

        renderer.Render(surface.Canvas, new SKSize(400, 100), deviceWidth: 400, time: 0, context: null);
        using var image = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);

        // The split is worked out on a 100-wide picture, then stretched: still half and half.
        Assert.Equal(SKColors.Red, bitmap.GetPixel(20, 50));
        Assert.Equal(SKColors.Blue, bitmap.GetPixel(380, 50));
    }

    static SKBitmap Draw(BackdropRenderer renderer, int width, int height, double time)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        renderer.Render(surface.Canvas, new SKRect(0, 0, width, height), time);
        using var image = surface.Snapshot();
        return SKBitmap.FromImage(image);
    }
}
