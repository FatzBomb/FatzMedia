namespace FatzMedia.Motion.Avalonia.Tests;

/// <summary>The sample animations copied next to the tests.</summary>
static class Samples
{
    /// <summary>A red 40x40 square that moves from x=25 to x=175 on a 200x100 canvas in 2 s, linearly (centre at y=50).</summary>
    public static string MovingBox => Path("moving-box.json");

    public static string CategoryPanels => Path("category-panels.json");

    public static string CorrectBurst => Path("correct-burst.json");

    public static string PulseLoop => Path("pulse-loop.json");

    public static string Path(string file) => System.IO.Path.Combine(AppContext.BaseDirectory, "Samples", file);
}
