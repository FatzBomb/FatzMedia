using System.Text.Json.Serialization;

namespace FatzMedia.Backgrounds;

/// <summary>
/// A background's colour controls: turn the colours round the colour wheel, and make them more or less colourful and
/// brighter or darker. <see cref="None"/> leaves them as made.
/// </summary>
/// <param name="Hue">Degrees round the colour wheel, -180 to 180; 0 as made.</param>
/// <param name="Saturation">How colourful, in percent: 0 grey, 100 as made, up to 200.</param>
/// <param name="Brightness">How bright, in percent: 0 black, 100 as made, up to 200.</param>
public sealed record ColourAdjust(double Hue = 0, double Saturation = 100, double Brightness = 100)
{
    // The weights of red, green and blue in what the eye sees as light (Rec. 709), as the SVG colour filters use.
    const double R = 0.2126;
    const double G = 0.7152;
    const double B = 0.0722;

    /// <summary>Gets the controls that change nothing.</summary>
    public static ColourAdjust None { get; } = new();

    /// <summary>Gets whether they change nothing.</summary>
    [JsonIgnore]
    public bool IsNone => Hue == 0 && Saturation == 100 && Brightness == 100;

    /// <summary>Gets whether every control is in its range.</summary>
    [JsonIgnore]
    public bool IsInRange => Hue is >= -180 and <= 180 && Saturation is >= 0 and <= 200 && Brightness is >= 0 and <= 200;

    /// <summary>Gets the saturation as a factor (1 as made), for FatzMedia.Video's <c>BaseVisualTransform.Saturation</c>.</summary>
    [JsonIgnore]
    public double SaturationFactor => Math.Clamp(Saturation, 0, 200) / 100;

    /// <summary>Gets the brightness as a factor (1 as made), for FatzMedia.Video's <c>BaseVisualTransform</c> red, green and blue gains.</summary>
    [JsonIgnore]
    public double BrightnessFactor => Math.Clamp(Brightness, 0, 200) / 100;

    /// <summary>The same controls, each brought into its range.</summary>
    /// <returns>The controls in range.</returns>
    public ColourAdjust Clamped() => new(Math.Clamp(Hue, -180, 180), Math.Clamp(Saturation, 0, 200), Math.Clamp(Brightness, 0, 200));

    /// <summary>
    /// The controls as a 4 by 5 colour matrix, row by row (red, green, blue, alpha; the fifth column adds, here always 0),
    /// the form Skia's <c>SKColorFilter.CreateColorMatrix</c> takes. Hue turns first, then saturation, then brightness.
    /// </summary>
    /// <returns>The 20 numbers.</returns>
    public float[] ToColorMatrix()
    {
        var m = Matrix();
        return
        [
            (float)m[0, 0], (float)m[0, 1], (float)m[0, 2], 0, 0,
            (float)m[1, 0], (float)m[1, 1], (float)m[1, 2], 0, 0,
            (float)m[2, 0], (float)m[2, 1], (float)m[2, 2], 0, 0,
            0, 0, 0, 1, 0,
        ];
    }

    /// <summary>Applies the controls to one colour.</summary>
    /// <param name="red">Red, 0 to 255.</param>
    /// <param name="green">Green, 0 to 255.</param>
    /// <param name="blue">Blue, 0 to 255.</param>
    /// <returns>The colour changed.</returns>
    public (byte Red, byte Green, byte Blue) Apply(byte red, byte green, byte blue)
    {
        var m = Matrix();
        return (Channel(m, 0), Channel(m, 1), Channel(m, 2));

        byte Channel(double[,] matrix, int row) =>
            (byte)Math.Round(Math.Clamp((matrix[row, 0] * red) + (matrix[row, 1] * green) + (matrix[row, 2] * blue), 0, 255));
    }

    double[,] Matrix()
    {
        var c = Clamped();
        var angle = c.Hue * Math.PI / 180;
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        double[,] hue =
        {
            { R + (cos * (1 - R)) - (sin * R), G - (cos * G) - (sin * G), B - (cos * B) + (sin * (1 - B)) },
            { R - (cos * R) + (sin * 0.143), G + (cos * (1 - G)) + (sin * 0.140), B - (cos * B) - (sin * 0.283) },
            { R - (cos * R) - (sin * (1 - R)), G - (cos * G) + (sin * G), B + (cos * (1 - B)) + (sin * B) },
        };
        var s = c.SaturationFactor;
        double[,] saturation =
        {
            { R + ((1 - R) * s), G - (G * s), B - (B * s) },
            { R - (R * s), G + ((1 - G) * s), B - (B * s) },
            { R - (R * s), G - (G * s), B + ((1 - B) * s) },
        };
        var product = new double[3, 3];
        for (var row = 0; row < 3; row++)
        {
            for (var column = 0; column < 3; column++)
            {
                double sum = 0;
                for (var k = 0; k < 3; k++)
                    sum += saturation[row, k] * hue[k, column];
                product[row, column] = sum * c.BrightnessFactor;
            }
        }

        return product;
    }
}

/// <summary>Colour codes as backgrounds write them: <c>#RRGGBB</c>.</summary>
public static class ColourCode
{
    /// <summary>Reads a colour code (<c>#RRGGBB</c>; letters in either case).</summary>
    /// <param name="code">The code.</param>
    /// <param name="colour">The colour read.</param>
    /// <returns>True when it is a colour code.</returns>
    public static bool TryParse(string? code, out (byte Red, byte Green, byte Blue) colour)
    {
        colour = default;
        var text = code?.Trim();
        if (text is not { Length: 7 } || text[0] != '#'
            || !uint.TryParse(text.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var value))
            return false;
        colour = ((byte)(value >> 16), (byte)(value >> 8), (byte)value);
        return true;
    }

    /// <summary>Writes a colour as its code.</summary>
    /// <param name="red">Red.</param>
    /// <param name="green">Green.</param>
    /// <param name="blue">Blue.</param>
    /// <returns>The code, <c>#RRGGBB</c>.</returns>
    public static string Format(byte red, byte green, byte blue) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"#{red:X2}{green:X2}{blue:X2}");
}
