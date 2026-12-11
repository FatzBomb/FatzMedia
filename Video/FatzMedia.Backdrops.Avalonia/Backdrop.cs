using Avalonia.Media;

namespace FatzMedia.Backdrops.Avalonia;

/// <summary>
/// A drawn backdrop: a Skia shader (SkSL) and the settings it is drawn with. A backdrop is only text and numbers, so it
/// costs nothing to load and plays at any size; <see cref="BackdropFile"/> reads and writes it as a <c>.backdrop</c> file.
/// </summary>
/// <remarks>
/// <para>The shader is a Skia runtime effect: <c>half4 main(float2 p)</c>, with <c>p</c> in pixels from the top left.
/// It may declare <c>uniform float2 size</c> (the size it is drawn at, in pixels) and <c>uniform float time</c> (seconds
/// the backdrop has run, already multiplied by <see cref="Speed"/>). Each of <see cref="Colours"/> is a
/// <c>uniform half3</c> (or <c>float3</c>) of red, green and blue from 0 to 1; each of <see cref="Numbers"/> a
/// <c>uniform float</c>.</para>
/// <para>Immutable: change one with <c>with</c> (<see cref="WithColour"/> and <see cref="WithNumber"/> for one value).</para>
/// </remarks>
public sealed record Backdrop
{
    /// <summary>Gets the name people see, for example "Blue stage curtain".</summary>
    public required string Name { get; init; }

    /// <summary>Gets the shader's source (SkSL).</summary>
    public required string Shader { get; init; }

    /// <summary>Gets how fast it moves: 1 as made, 0.5 half speed, 2 double, 0 still.</summary>
    public double Speed { get; init; } = 1;

    /// <summary>
    /// Gets the widest it is worked out at, in pixels; a wider screen gets that picture stretched (soft backdrops such as
    /// cloth or smoke do not show it, and a 4K screen costs a fifth of the work). 0 draws it at full size.
    /// </summary>
    public int MaxDrawnWidth { get; init; }

    /// <summary>Gets the colours people can change, in the order they are shown.</summary>
    public IReadOnlyList<BackdropColour> Colours { get; init; } = [];

    /// <summary>Gets the other settings people can change (how many pleats, how strong a glow), in the order they are shown.</summary>
    public IReadOnlyList<BackdropNumber> Numbers { get; init; } = [];

    /// <summary>Returns a copy with one colour changed (the one feeding <paramref name="uniform"/>); unknown names change nothing.</summary>
    /// <param name="uniform">The colour's uniform name.</param>
    /// <param name="value">The new colour (its alpha is not used).</param>
    /// <returns>The changed copy.</returns>
    public Backdrop WithColour(string uniform, Color value) =>
        this with { Colours = [.. Colours.Select(c => c.Uniform == uniform ? c with { Value = value } : c)] };

    /// <summary>Returns a copy with one number changed (the one feeding <paramref name="uniform"/>), kept inside its range.</summary>
    /// <param name="uniform">The number's uniform name.</param>
    /// <param name="value">The new value.</param>
    /// <returns>The changed copy.</returns>
    public Backdrop WithNumber(string uniform, double value) =>
        this with { Numbers = [.. Numbers.Select(n => n.Uniform == uniform ? n with { Value = Math.Clamp(value, n.Minimum, n.Maximum) } : n)] };

    /// <inheritdoc />
    public bool Equals(Backdrop? other) =>
        other is not null && Name == other.Name && Shader == other.Shader && Speed.Equals(other.Speed) && MaxDrawnWidth == other.MaxDrawnWidth
        && Colours.SequenceEqual(other.Colours) && Numbers.SequenceEqual(other.Numbers);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Name, Shader, Speed, MaxDrawnWidth, Colours.Count, Numbers.Count);
}

/// <summary>A colour of a <see cref="Backdrop"/> that people can change.</summary>
/// <param name="Uniform">The shader's uniform it feeds (a <c>half3</c> or <c>float3</c>).</param>
/// <param name="Label">What people see, for example "Shadows".</param>
/// <param name="Value">The colour (its alpha is not used).</param>
public sealed record BackdropColour(string Uniform, string Label, Color Value);

/// <summary>A number of a <see cref="Backdrop"/> that people can change, with the range that makes sense for it.</summary>
/// <param name="Uniform">The shader's uniform it feeds (a <c>float</c>).</param>
/// <param name="Label">What people see, for example "Pleats".</param>
/// <param name="Value">The value.</param>
/// <param name="Minimum">The lowest it may be.</param>
/// <param name="Maximum">The highest it may be.</param>
public sealed record BackdropNumber(string Uniform, string Label, double Value, double Minimum, double Maximum);
