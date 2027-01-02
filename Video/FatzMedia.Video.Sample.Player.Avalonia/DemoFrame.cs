namespace FatzMedia.Video.Sample.Player.Avalonia;

/// <summary>The Frame button at startup: a smaller picture with the background around it.</summary>
enum DemoFrame
{
    Off,
    On,

    /// <summary>Framed and full size in turn, every 1.5 seconds, to check resizing while the video plays.</summary>
    Cycle,
}
