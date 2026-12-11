using Avalonia.Media;

namespace FatzMedia.Backdrops.Avalonia.Tests;

/// <summary>Small backdrops whose pictures are easy to check by pixel.</summary>
static class Shaders
{
    /// <summary>One colour everywhere: <c>tint</c>.</summary>
    public const string Solid = "uniform half3 tint; half4 main(float2 p) { return half4(tint, 1); }";

    /// <summary>Red rising with time: <c>time</c> 5 gives red 0.5.</summary>
    public const string Timed = "uniform float time; half4 main(float2 p) { return half4(half(fract(time / 10.0)), 0, 0, 1); }";

    /// <summary>The left half <c>left</c>, the right half <c>right</c> (reads <c>size</c>).</summary>
    public const string Split =
        "uniform float2 size; uniform half3 left; uniform half3 right; half4 main(float2 p) { return p.x < size.x * 0.5 ? half4(left, 1) : half4(right, 1); }";

    /// <summary>Red from a number, <c>level</c>.</summary>
    public const string Level = "uniform float level; half4 main(float2 p) { return half4(half(level), 0, 0, 1); }";

    public static Backdrop SolidBackdrop(Color tint) => new()
    {
        Name = "Solid",
        Shader = Solid,
        Colours = [new BackdropColour("tint", "Tint", tint)],
    };

    public static Backdrop SplitBackdrop(Color left, Color right) => new()
    {
        Name = "Split",
        Shader = Split,
        Colours = [new BackdropColour("left", "Left", left), new BackdropColour("right", "Right", right)],
    };
}
