using FatzMedia.Video.Sample.Player.Shared;
using FatzMedia.Video.Sample.Player.Shared.Presentation;

namespace FatzMedia.Video.Sample.Player.Avalonia;

/// <summary>
/// The command line of this run. Every flag is shared with the WPF and WinForms players
/// (<see cref="PlayerStartupOptions"/>: media file or http(s) URL, <c>--url=</c>, <c>--mode=</c>,
/// <c>--native=</c>, <c>--renderer=</c>, <c>--software</c>, <c>--surface=</c>, <c>--decoding=</c>,
/// <c>--players=</c>, <c>--second-screen=</c>, ...); this player's own
/// are <c>--backdrop</c>, <c>--frame</c> and the <c>--ui-stall=</c> rig.
/// </summary>
static class StartupOptions
{
    public static PlayerStartupOptions Current { get; set; } = new();

    /// <summary>The A/B swap demo command line (<c>--ab-demo=</c>, Stage 051A); the demo runs when it has a source.</summary>
    public static AbSwapDemoOptions AbSwapDemo { get; set; } = new();

    /// <summary>The moving background behind the picture (<c>--backdrop</c>, <c>--backdrop=&lt;file&gt;</c>; see <see cref="DemoBackdrop"/>).</summary>
    public static (bool Show, string? File) Backdrop { get; set; }

    /// <summary>Whether the picture starts framed (<c>--frame</c>), or grows and shrinks by itself (<c>--frame=cycle</c>).</summary>
    public static DemoFrame Frame { get; set; }

    /// <summary>The UI-stall rig (<c>--ui-stall=</c>), or null (debug only; see <see cref="UiStallProbe"/>).</summary>
    public static UiStallProbe? UiStall { get; set; }
}
