using Avalonia.Media;
using FatzMedia.Backdrops.Avalonia;

namespace FatzMedia.Video.Sample.Player.Avalonia;

/// <summary>
/// The moving background the player shows behind the picture (the Backdrop button, or <c>--backdrop</c>;
/// <c>--backdrop=&lt;file&gt;</c> shows a <c>.backdrop</c> file instead), to check
/// <see cref="PlayerCore.TransparentBackground"/>: bright diagonal bands, so black left behind is easy to see.
/// </summary>
static class DemoBackdrop
{
    const string Flag = "--backdrop";

    public static Backdrop Create() => new()
    {
        Name = "Moving bands",
        Shader = """
            uniform float2 size;
            uniform float time;
            uniform half3 first;
            uniform half3 second;
            half4 main(float2 p) {
                float2 uv = p / size.y;
                float wave = sin((uv.x + uv.y) * 7.0 + time * 1.5 + sin(uv.y * 4.0 + time) * 0.6);
                return half4(mix(first, second, half(0.5 + 0.5 * wave)), 1);
            }
            """,
        Colours =
        [
            new BackdropColour("first", "First", Color.FromRgb(0x18, 0x6A, 0xC8)),
            new BackdropColour("second", "Second", Color.FromRgb(0xC8, 0x3C, 0x9A)),
        ],
    };

    /// <summary>Whether the command line asks for the backdrop, and the file it names (null for the built-in one).</summary>
    public static (bool Show, string? File) Parse(IReadOnlyList<string> args)
    {
        foreach (var arg in args)
        {
            if (arg.Equals(Flag, StringComparison.OrdinalIgnoreCase))
                return (true, null);
            if (arg.StartsWith(Flag + "=", StringComparison.OrdinalIgnoreCase))
                return (true, arg[(Flag.Length + 1)..].Trim('"'));
        }

        return (false, null);
    }
}
