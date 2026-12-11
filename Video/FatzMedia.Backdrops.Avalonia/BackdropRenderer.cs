using System.Collections.Concurrent;
using SkiaSharp;

namespace FatzMedia.Backdrops.Avalonia;

/// <summary>
/// Draws one <see cref="Backdrop"/> with Skia: compiles its shader (once per distinct shader, shared), checks that the
/// settings fit the shader, and draws a frame at a given time. <see cref="BackdropView"/> uses it on the render thread;
/// it also draws offscreen (previews, pictures for a list, tests).
/// </summary>
/// <remarks>
/// Not thread-safe: draw from one thread at a time. A backdrop whose shader does not compile, or whose settings do not
/// fit it, is drawn as a plain area of its first colour (black when it has none), and <see cref="Problems"/> says why.
/// </remarks>
public sealed class BackdropRenderer : IDisposable
{
    /// <summary>Time wraps round after this many seconds, so the shader's sums keep their precision on a long night.</summary>
    public const double TimeWrapSeconds = 3600;

    static readonly ConcurrentDictionary<string, Lazy<(SKRuntimeEffect? Effect, string Errors)>> Compiled = new(StringComparer.Ordinal);

    readonly SKRuntimeEffect? _effect;
    readonly bool _hasSize;
    readonly bool _hasTime;
    readonly SKColor _fallback;
    SKSurface? _drawn;
    GRContext? _drawnContext;

    /// <summary>Prepares a backdrop for drawing.</summary>
    /// <param name="backdrop">The backdrop.</param>
    public BackdropRenderer(Backdrop backdrop)
    {
        ArgumentNullException.ThrowIfNull(backdrop);
        Backdrop = backdrop;
        _fallback = backdrop.Colours.Count > 0
            ? new SKColor(backdrop.Colours[0].Value.R, backdrop.Colours[0].Value.G, backdrop.Colours[0].Value.B)
            : SKColors.Black;

        var (effect, errors) = Compile(backdrop.Shader);
        if (effect is null)
        {
            Problems = [errors];
            return;
        }

        var problems = Check(effect, backdrop);
        Problems = problems;
        if (problems.Count > 0)
            return;
        _effect = effect;
        _hasSize = effect.Uniforms.Contains("size");
        _hasTime = effect.Uniforms.Contains("time");
    }

    /// <summary>Gets the backdrop being drawn.</summary>
    public Backdrop Backdrop { get; }

    /// <summary>Gets why the backdrop cannot be drawn as made (the shader's errors, or settings that do not fit it); empty when it can.</summary>
    public IReadOnlyList<string> Problems { get; }

    /// <summary>Gets whether the backdrop draws as made (no <see cref="Problems"/>).</summary>
    public bool IsValid => _effect is not null;

    /// <summary>Gets whether the picture changes with time (the shader reads <c>time</c> and the speed is above 0).</summary>
    public bool IsMoving => _hasTime && Backdrop.Speed > 0;

    /// <summary>Checks a backdrop without keeping anything: its shader's errors, and settings that do not fit the shader.</summary>
    /// <param name="backdrop">The backdrop.</param>
    /// <returns>The problems; empty when it draws as made.</returns>
    public static IReadOnlyList<string> Validate(Backdrop backdrop)
    {
        ArgumentNullException.ThrowIfNull(backdrop);
        var (effect, errors) = Compile(backdrop.Shader);
        return effect is null ? [errors] : Check(effect, backdrop);
    }

    /// <summary>Draws the backdrop over <paramref name="bounds"/> at a time.</summary>
    /// <param name="canvas">Where to draw.</param>
    /// <param name="bounds">The area to fill.</param>
    /// <param name="time">The backdrop's own time in seconds: how long it has run, already multiplied by its speed.</param>
    public void Render(SKCanvas canvas, SKRect bounds, double time)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        using var paint = new SKPaint();
        if (_effect is null)
        {
            paint.Color = _fallback;
            canvas.DrawRect(bounds, paint);
            return;
        }

        using var uniforms = new SKRuntimeEffectUniforms(_effect);
        if (_hasSize)
            uniforms["size"] = new[] { bounds.Width, bounds.Height };
        if (_hasTime)
            uniforms["time"] = (float)(time % TimeWrapSeconds);
        foreach (var colour in Backdrop.Colours)
        {
            if (uniforms.Contains(colour.Uniform))
                uniforms[colour.Uniform] = Rgb(colour);
        }

        foreach (var number in Backdrop.Numbers)
        {
            if (uniforms.Contains(number.Uniform))
                uniforms[number.Uniform] = (float)number.Value;
        }

        using var children = new SKRuntimeEffectChildren(_effect);
        using var shader = _effect.ToShader(uniforms, children, SKMatrix.CreateTranslation(bounds.Left, bounds.Top));
        paint.Shader = shader;
        canvas.DrawRect(bounds, paint);
    }

    /// <summary>
    /// Draws the backdrop over a whole canvas of <paramref name="size"/> that covers <paramref name="deviceWidth"/> pixels on
    /// the screen: straight onto it when that is no more than <see cref="Backdrop.MaxDrawnWidth"/> (or that is 0), else worked
    /// out at that width in a picture kept for the next frame (on the graphics card when <paramref name="context"/> is given)
    /// and stretched to fit.
    /// </summary>
    /// <param name="canvas">Where to draw.</param>
    /// <param name="size">The area to fill, from the canvas's origin.</param>
    /// <param name="deviceWidth">How many screen pixels that area is wide.</param>
    /// <param name="time">The backdrop's own time in seconds (see <see cref="Render(SKCanvas, SKRect, double)"/>).</param>
    /// <param name="context">The graphics card's context the canvas draws with, or null for a picture in memory.</param>
    public void Render(SKCanvas canvas, SKSize size, double deviceWidth, double time, GRContext? context)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        var whole = new SKRect(0, 0, size.Width, size.Height);
        var maxWidth = Backdrop.MaxDrawnWidth;
        if (maxWidth <= 0 || deviceWidth <= maxWidth || _effect is null || size.Width <= 0 || size.Height <= 0)
        {
            ReleaseDrawn();
            Render(canvas, whole, time);
            return;
        }

        var height = Math.Max(1, (int)Math.Round(maxWidth * (double)size.Height / size.Width));
        if (_drawn is null || !ReferenceEquals(_drawnContext, context)
            || _drawn.Canvas.DeviceClipBounds.Width != maxWidth || _drawn.Canvas.DeviceClipBounds.Height != height)
        {
            ReleaseDrawn();
            var info = new SKImageInfo(maxWidth, height, SKColorType.Rgba8888, SKAlphaType.Premul);
            _drawn = context is null ? SKSurface.Create(info) : SKSurface.Create(context, false, info);
            _drawnContext = context;
            if (_drawn is null)
            {
                Render(canvas, whole, time);
                return;
            }
        }

        Render(_drawn.Canvas, new SKRect(0, 0, maxWidth, height), time);
        using var picture = _drawn.Snapshot();
        using var paint = new SKPaint();
        canvas.DrawImage(picture, new SKRect(0, 0, maxWidth, height), whole, new SKSamplingOptions(SKFilterMode.Linear), paint);
    }

    /// <summary>Releases the picture kept for stretching (the compiled shader is shared and stays).</summary>
    public void Dispose() => ReleaseDrawn();

    void ReleaseDrawn()
    {
        _drawn?.Dispose();
        _drawn = null;
        _drawnContext = null;
    }

    static float[] Rgb(BackdropColour colour) => [colour.Value.R / 255f, colour.Value.G / 255f, colour.Value.B / 255f];

    static (SKRuntimeEffect? Effect, string Errors) Compile(string shader) =>
        Compiled.GetOrAdd(shader, source => new Lazy<(SKRuntimeEffect?, string)>(() =>
        {
            var effect = SKRuntimeEffect.CreateShader(source, out var errors);
            return (effect, effect is null ? "The shader does not compile: " + errors : "");
        })).Value;

    static List<string> Check(SKRuntimeEffect effect, Backdrop backdrop)
    {
        var problems = new List<string>();
        if (effect.Children.Count > 0)
            problems.Add("The shader asks for pictures (" + string.Join(", ", effect.Children) + "); backdrops cannot hold pictures yet.");

        using var uniforms = new SKRuntimeEffectUniforms(effect);
        var fed = new HashSet<string>(StringComparer.Ordinal) { "size", "time" };
        foreach (var colour in backdrop.Colours)
        {
            if (!fed.Add(colour.Uniform))
                problems.Add($"'{colour.Uniform}' is set more than once.");
            else if (!uniforms.Contains(colour.Uniform))
                problems.Add($"The colour '{colour.Label}' feeds '{colour.Uniform}', which the shader does not have.");
            else if (!Fits(uniforms, colour.Uniform, Rgb(colour)))
                problems.Add($"The shader's '{colour.Uniform}' must be a half3 or float3 to take the colour '{colour.Label}'.");
        }

        foreach (var number in backdrop.Numbers)
        {
            if (!fed.Add(number.Uniform))
                problems.Add($"'{number.Uniform}' is set more than once.");
            else if (!uniforms.Contains(number.Uniform))
                problems.Add($"The number '{number.Label}' feeds '{number.Uniform}', which the shader does not have.");
            else if (!Fits(uniforms, number.Uniform, (float)number.Value))
                problems.Add($"The shader's '{number.Uniform}' must be a float to take the number '{number.Label}'.");
        }

        if (uniforms.Contains("size") && !Fits(uniforms, "size", new SKSize(1, 1)))
            problems.Add("The shader's 'size' must be a float2.");
        if (uniforms.Contains("time") && !Fits(uniforms, "time", 0f))
            problems.Add("The shader's 'time' must be a float.");
        foreach (var name in effect.Uniforms)
        {
            if (!fed.Contains(name))
                problems.Add($"The shader's '{name}' has no value in the backdrop's settings.");
        }

        return problems;
    }

    static bool Fits(SKRuntimeEffectUniforms uniforms, string name, SKRuntimeEffectUniform value)
    {
        try
        {
            uniforms[name] = value;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
