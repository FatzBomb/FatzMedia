using FatzMedia.Backgrounds;
using SkiaSharp;

namespace FatzMedia.Backdrops.Avalonia;

/// <summary>
/// A <see cref="Background"/> made ready to draw: its files read, its pictures decoded, its backdrops compiled, each layer
/// with its opacity and colour controls. Made off the UI thread by <see cref="BackgroundView"/>, drawn and released on
/// the render thread.
/// </summary>
sealed class BackgroundScene : IDisposable
{
    BackgroundScene(IReadOnlyList<SceneLayer> layers, IReadOnlyList<string> problems)
    {
        Layers = layers;
        Problems = problems;
    }

    /// <summary>Gets the layers, bottom first (one for a background that is not layered; none for a video).</summary>
    public IReadOnlyList<SceneLayer> Layers { get; }

    /// <summary>Gets what could not be drawn as given, in plain words.</summary>
    public IReadOnlyList<string> Problems { get; }

    /// <summary>Gets whether any layer moves.</summary>
    public bool IsMoving => Layers.Any(l => l.Renderer is { IsMoving: true });

    /// <summary>Reads and prepares a background. A layer whose file cannot be read is left out and named in <see cref="Problems"/>.</summary>
    /// <param name="background">The background.</param>
    /// <param name="resolve">Turns a file name as the background gives it into the file to read.</param>
    /// <returns>The scene.</returns>
    public static BackgroundScene Load(Background background, Func<string, string> resolve)
    {
        var problems = new List<string>(background.Check());
        var layers = new List<SceneLayer>();
        if (problems.Count == 0)
        {
            if (background.Kind == BackgroundKind.Layers)
            {
                // The whole background's colour controls and opacity go on every layer.
                foreach (var layer in background.Layers!)
                    Add(layer, background.Adjust, background.Opacity);
            }
            else
            {
                Add(background, null, 1);
            }
        }

        return new BackgroundScene(layers, problems);

        void Add(Background part, ColourAdjust? outer, double outerOpacity)
        {
            var filter = Filter(part.Adjust, outer);
            var opacity = Math.Clamp(part.Opacity * outerOpacity, 0, 1);
            try
            {
                switch (part.Kind)
                {
                    case BackgroundKind.Colour when ColourCode.TryParse(part.Source, out var c):
                        layers.Add(new SceneLayer(opacity, filter) { Colour = new SKColor(c.Red, c.Green, c.Blue) });
                        break;
                    case BackgroundKind.Picture:
                        var path = resolve(part.Source);
                        var image = SKImage.FromEncodedData(path) ?? throw new InvalidDataException("it is not a picture this program can read");
                        layers.Add(new SceneLayer(opacity, filter) { Picture = image });
                        break;
                    case BackgroundKind.Backdrop:
                        var backdrop = BackdropChanges.Apply(BackdropFile.Load(resolve(part.Source)), part.Backdrop);
                        var renderer = new BackdropRenderer(backdrop);
                        problems.AddRange(renderer.Problems);
                        layers.Add(new SceneLayer(opacity, filter) { Renderer = renderer });
                        break;
                    default:
                        filter?.Dispose();   // a video: the app plays it
                        break;
                }
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                filter?.Dispose();
                problems.Add($"\"{part.Source}\" cannot be shown: {e.Message}");
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var layer in Layers)
            layer.Dispose();
    }

    // The colour controls of a layer and of the whole background, one after the other, as one Skia filter (null: none).
    static SKColorFilter? Filter(ColourAdjust? inner, ColourAdjust? outer)
    {
        var first = inner is { IsNone: false } a ? SKColorFilter.CreateColorMatrix(a.ToColorMatrix()) : null;
        var second = outer is { IsNone: false } b ? SKColorFilter.CreateColorMatrix(b.ToColorMatrix()) : null;
        if (first is null || second is null)
            return first ?? second;
        var both = SKColorFilter.CreateCompose(second, first);
        first.Dispose();
        second.Dispose();
        return both;
    }
}

/// <summary>One layer of a <see cref="BackgroundScene"/>: a colour, a picture or a backdrop, with its opacity and colour filter.</summary>
/// <param name="Opacity">How much of it shows, 0 to 1.</param>
/// <param name="Filter">Its colour controls, or null.</param>
sealed record SceneLayer(double Opacity, SKColorFilter? Filter) : IDisposable
{
    /// <summary>Gets the flat colour, for a colour layer.</summary>
    public SKColor? Colour { get; init; }

    /// <summary>Gets the picture, for a picture layer.</summary>
    public SKImage? Picture { get; init; }

    /// <summary>Gets the backdrop, for a backdrop layer.</summary>
    public BackdropRenderer? Renderer { get; init; }

    /// <summary>Draws the layer over what is drawn already.</summary>
    /// <param name="canvas">The canvas.</param>
    /// <param name="size">The area to fill.</param>
    /// <param name="deviceWidth">The area's width in screen pixels (a backdrop works out at most its own width).</param>
    /// <param name="time">The backdrop's time, in seconds.</param>
    /// <param name="context">The GPU context, if any.</param>
    public void Draw(SKCanvas canvas, SKSize size, double deviceWidth, double time, GRContext? context)
    {
        if (Opacity <= 0)
            return;
        using var paint = new SKPaint
        {
            Color = SKColors.White.WithAlpha((byte)Math.Round(Opacity * 255)),
            ColorFilter = Filter,
        };
        if (Colour is { } colour)
        {
            paint.Color = colour.WithAlpha(paint.Color.Alpha);
            canvas.DrawRect(new SKRect(0, 0, size.Width, size.Height), paint);
            return;
        }

        var layer = canvas.SaveLayer(paint);
        try
        {
            if (Picture is { } picture)
            {
                // Fill the area and crop what is over, keeping the picture's shape.
                var scale = Math.Max(size.Width / picture.Width, size.Height / picture.Height);
                var width = picture.Width * scale;
                var height = picture.Height * scale;
                var at = new SKRect((size.Width - width) / 2, (size.Height - height) / 2, (size.Width + width) / 2, (size.Height + height) / 2);
                using var sampled = new SKPaint();
                canvas.DrawImage(picture, at, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), sampled);
            }
            else
            {
                Renderer?.Render(canvas, size, deviceWidth, time, context);
            }
        }
        finally
        {
            canvas.RestoreToCount(layer);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Filter?.Dispose();
        Picture?.Dispose();
        Renderer?.Dispose();
    }
}
