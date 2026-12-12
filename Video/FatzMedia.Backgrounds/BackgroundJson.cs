using System.Text.Json;
using System.Text.Json.Serialization;

namespace FatzMedia.Backgrounds;

/// <summary>
/// Reads and writes a <see cref="Background"/> as JSON, for an app to keep in its theme or game files. Only what is set is
/// written (no colour controls, no backdrop settings, full opacity and no layers are left out), with the kind in words:
/// <c>{"kind":"backdrop","source":"Blue stage curtain.backdrop","adjust":{"hue":-24,"saturation":100,"brightness":85}}</c>.
/// </summary>
public static class BackgroundJson
{
    /// <summary>Gets the options the background is written and read with; an app that embeds it in its own JSON uses these for it.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter<BackgroundKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        RespectNullableAnnotations = true,
    };

    /// <summary>Writes a background.</summary>
    /// <param name="background">The background.</param>
    /// <returns>Its JSON.</returns>
    public static string Write(Background background)
    {
        ArgumentNullException.ThrowIfNull(background);
        return JsonSerializer.Serialize(Sparse(background), Options);
    }

    /// <summary>Reads a background and checks it (<see cref="Background.Check"/>).</summary>
    /// <param name="json">Its JSON.</param>
    /// <returns>The background.</returns>
    /// <exception cref="InvalidDataException">The JSON is not a background, or the background is not whole (the message says why).</exception>
    public static Background Read(string json)
    {
        Background? background;
        try
        {
            background = JsonSerializer.Deserialize<Background>(json, Options);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("This is not a background: " + e.Message, e);
        }

        if (background is null)
            throw new InvalidDataException("This is not a background: it is empty.");
        var problems = background.Check();
        if (problems.Count > 0)
            throw new InvalidDataException(string.Join(" ", problems));
        return background;
    }

    // Leaves out what changes nothing, so the JSON says only what was set.
    static Background Sparse(Background background) => background with
    {
        Adjust = background.Adjust is { IsNone: false } adjust ? adjust : null,
        Backdrop = background.Backdrop is { IsEmpty: false } settings ? settings : null,
        Layers = background.Layers?.Select(Sparse).ToList(),
    };
}
