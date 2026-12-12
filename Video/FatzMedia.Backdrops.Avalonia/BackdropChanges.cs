using Avalonia.Media;
using FatzMedia.Backgrounds;

namespace FatzMedia.Backdrops.Avalonia;

/// <summary>A background's own backdrop settings (<see cref="BackdropSettings"/>) put on a backdrop, and worked out from an edited one.</summary>
public static class BackdropChanges
{
    /// <summary>The backdrop with a background's settings put on it; settings it has no uniform for are left out.</summary>
    /// <param name="backdrop">The backdrop as its file has it.</param>
    /// <param name="settings">The background's settings; null changes nothing.</param>
    /// <returns>The backdrop as the background shows it.</returns>
    public static Backdrop Apply(Backdrop backdrop, BackdropSettings? settings)
    {
        ArgumentNullException.ThrowIfNull(backdrop);
        if (settings is null)
            return backdrop;
        var result = backdrop;
        if (settings.Speed is { } speed)
            result = result with { Speed = Math.Clamp(speed, 0, BackdropSettings.MaximumSpeed) };
        foreach (var (uniform, code) in settings.Colours)
        {
            if (ColourCode.TryParse(code, out var c))
                result = result.WithColour(uniform, Color.FromRgb(c.Red, c.Green, c.Blue));
        }

        foreach (var (uniform, value) in settings.Numbers)
            result = result.WithNumber(uniform, value);
        return result;
    }

    /// <summary>The settings that turn a backdrop as its file has it into an edited one: only what differs.</summary>
    /// <param name="original">The backdrop as its file has it.</param>
    /// <param name="edited">The backdrop as edited (the same shader, colours and numbers).</param>
    /// <returns>The settings; empty (<see cref="BackdropSettings.IsEmpty"/>) when nothing differs.</returns>
    public static BackdropSettings Between(Backdrop original, Backdrop edited)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(edited);
        var colours = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var colour in edited.Colours)
        {
            var before = original.Colours.FirstOrDefault(c => c.Uniform == colour.Uniform);
            if (before is null || Rgb(before.Value) != Rgb(colour.Value))
                colours[colour.Uniform] = ColourCode.Format(colour.Value.R, colour.Value.G, colour.Value.B);
        }

        var numbers = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var number in edited.Numbers)
        {
            var before = original.Numbers.FirstOrDefault(n => n.Uniform == number.Uniform);
            if (before is null || !before.Value.Equals(number.Value))
                numbers[number.Uniform] = number.Value;
        }

        return new BackdropSettings
        {
            Speed = original.Speed.Equals(edited.Speed) ? null : edited.Speed,
            Colours = colours,
            Numbers = numbers,
        };
    }

    static (byte, byte, byte) Rgb(Color colour) => (colour.R, colour.G, colour.B);
}
