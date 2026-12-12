using System.Text.Json.Serialization;

namespace FatzMedia.Backgrounds;

/// <summary>What a background is made of.</summary>
public enum BackgroundKind
{
    /// <summary>One flat colour (<see cref="Background.Source"/> is its code, <c>#RRGGBB</c>).</summary>
    Colour,

    /// <summary>A still picture file, filling the screen (cropped, never stretched).</summary>
    Picture,

    /// <summary>A video file, looping. The app plays it with its own player (FatzMedia.Video).</summary>
    Video,

    /// <summary>A drawn backdrop (a <c>.backdrop</c> file, FatzMedia.Backdrops.Avalonia).</summary>
    Backdrop,

    /// <summary>Other backgrounds drawn one over another (<see cref="Background.Layers"/>, bottom first).</summary>
    Layers,
}

/// <summary>
/// A screen's background, as data an app saves with its theme or game: what it is, its file or colour, its colour controls
/// and, for a drawn backdrop, its own settings. Read and write it with <see cref="BackgroundJson"/>.
/// </summary>
/// <remarks>
/// File names are kept as given: the app decides what a name that is not a full path is relative to (its theme or game
/// folder). Every kind takes the colour controls (<see cref="Adjust"/>); only a backdrop has more (<see cref="Backdrop"/>).
/// </remarks>
public sealed record Background
{
    /// <summary>Gets what the background is made of.</summary>
    public required BackgroundKind Kind { get; init; }

    /// <summary>Gets the colour code (<c>#RRGGBB</c>) for <see cref="BackgroundKind.Colour"/>, or the file for a picture, video or backdrop; "" for layers.</summary>
    [JsonIgnore]
    public string Source { get; init; } = "";

    // The source as JSON writes it: left out when there is none (layers).
    [JsonInclude]
    [JsonPropertyName("source")]
    internal string? WrittenSource
    {
        get => Source.Length == 0 ? null : Source;
        init => Source = value ?? "";
    }

    /// <summary>Gets the colour controls (hue, saturation, brightness); null leaves the colours as made.</summary>
    public ColourAdjust? Adjust { get; init; }

    /// <summary>Gets a backdrop's own settings changed for this background (its colours, numbers, speed); null keeps the file's.</summary>
    public BackdropSettings? Backdrop { get; init; }

    /// <summary>Gets how much of it shows, 0 to 1: as one of <see cref="Layers"/>, how much of what is under it shows through.</summary>
    [JsonIgnore]
    public double Opacity { get; init; } = 1;

    // The opacity as JSON writes it: left out when full (BackgroundJson).
    [JsonInclude]
    [JsonPropertyName("opacity")]
    internal double? WrittenOpacity
    {
        get => Opacity == 1 ? null : Opacity;
        init => Opacity = value ?? 1;
    }

    /// <summary>Gets the backgrounds drawn one over another, bottom first, for <see cref="BackgroundKind.Layers"/>; null otherwise.</summary>
    public IReadOnlyList<Background>? Layers { get; init; }

    /// <summary>A flat colour.</summary>
    /// <param name="code">Its code, <c>#RRGGBB</c>.</param>
    /// <returns>The background.</returns>
    public static Background Colour(string code) => new() { Kind = BackgroundKind.Colour, Source = code };

    /// <summary>A still picture.</summary>
    /// <param name="file">The picture file.</param>
    /// <returns>The background.</returns>
    public static Background Picture(string file) => new() { Kind = BackgroundKind.Picture, Source = file };

    /// <summary>A looping video.</summary>
    /// <param name="file">The video file.</param>
    /// <returns>The background.</returns>
    public static Background Video(string file) => new() { Kind = BackgroundKind.Video, Source = file };

    /// <summary>A drawn backdrop.</summary>
    /// <param name="file">The <c>.backdrop</c> file.</param>
    /// <returns>The background.</returns>
    public static Background Drawn(string file) => new() { Kind = BackgroundKind.Backdrop, Source = file };

    /// <summary>Backgrounds drawn one over another.</summary>
    /// <param name="layers">The layers, bottom first.</param>
    /// <returns>The background.</returns>
    public static Background Layered(params IReadOnlyList<Background> layers) => new() { Kind = BackgroundKind.Layers, Layers = layers };

    /// <summary>Gets whether a video is part of it (the app plays that itself).</summary>
    [JsonIgnore]
    public bool HasVideo => Kind == BackgroundKind.Video || (Layers?.Any(l => l.HasVideo) ?? false);

    /// <summary>
    /// What is wrong with the background as data, in plain words; empty when nothing is. It does not look at files: a
    /// missing file shows when the background is drawn.
    /// </summary>
    /// <returns>The problems found.</returns>
    public IReadOnlyList<string> Check()
    {
        var problems = new List<string>();
        CheckInto(this, top: true, problems);
        return problems;
    }

    /// <inheritdoc />
    public bool Equals(Background? other) =>
        other is not null
        && Kind == other.Kind
        && Source == other.Source
        && Adjust == other.Adjust
        && Equals(Backdrop, other.Backdrop)
        && Opacity.Equals(other.Opacity)
        && (Layers ?? []).SequenceEqual(other.Layers ?? []);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Kind, Source, Adjust, Backdrop, Opacity, Layers?.Count ?? 0);

    static void CheckInto(Background background, bool top, List<string> problems)
    {
        var name = top ? "The background" : $"A layer ({background.Kind})";
        if (!Enum.IsDefined(background.Kind))
        {
            problems.Add($"{name} is of an unknown kind ({(int)background.Kind}).");
            return;
        }

        if (background.Opacity is < 0 or > 1 || double.IsNaN(background.Opacity))
            problems.Add($"{name} has an opacity outside 0 to 1 ({background.Opacity}).");
        if (background.Adjust is { } adjust && !adjust.IsInRange)
            problems.Add($"{name} has colour controls out of range (hue -180 to 180, saturation and brightness 0 to 200).");
        if (background.Backdrop is not null && background.Kind != BackgroundKind.Backdrop)
            problems.Add($"{name} has backdrop settings but is not a backdrop.");
        if (background.Backdrop is { } settings)
        {
            if (settings.Speed is { } speed && speed is not (>= 0 and <= BackdropSettings.MaximumSpeed))
                problems.Add($"{name} has a backdrop speed outside 0 to {BackdropSettings.MaximumSpeed}.");
            foreach (var (uniform, code) in settings.Colours)
            {
                if (!ColourCode.TryParse(code, out _))
                    problems.Add($"{name}'s backdrop colour \"{uniform}\" (\"{code}\") is not a colour code (#RRGGBB).");
            }

            foreach (var (uniform, number) in settings.Numbers)
            {
                if (!double.IsFinite(number))
                    problems.Add($"{name}'s backdrop number \"{uniform}\" is not a number.");
            }
        }

        switch (background.Kind)
        {
            case BackgroundKind.Colour when !ColourCode.TryParse(background.Source, out _):
                problems.Add($"{name}'s colour \"{background.Source}\" is not a colour code (#RRGGBB).");
                break;
            case BackgroundKind.Picture or BackgroundKind.Video or BackgroundKind.Backdrop when string.IsNullOrWhiteSpace(background.Source):
                problems.Add($"{name} names no file.");
                break;
            case BackgroundKind.Layers when !top:
                problems.Add("A layer cannot hold layers of its own.");
                break;
            case BackgroundKind.Layers when background.Layers is not { Count: > 0 }:
                problems.Add($"{name} has no layers.");
                break;
            case BackgroundKind.Layers:
                if (background.Layers.Any(l => l.Kind == BackgroundKind.Video))
                    problems.Add("A video cannot be a layer (play it as the whole background).");
                foreach (var layer in background.Layers)
                    CheckInto(layer, top: false, problems);
                break;
        }

        if (background.Kind != BackgroundKind.Layers && background.Layers is not null)
            problems.Add($"{name} has layers but is not of the Layers kind.");
    }
}

/// <summary>A drawn backdrop's own settings, changed for one background; anything left out keeps the backdrop file's value.</summary>
public sealed record BackdropSettings
{
    /// <summary>The fastest a backdrop runs: ten times as made.</summary>
    public const double MaximumSpeed = 10;

    /// <summary>Gets how fast it moves (1 as made, 0 still); null keeps the file's speed.</summary>
    public double? Speed { get; init; }

    /// <summary>Gets colours by the backdrop's uniform name, as codes (<c>#RRGGBB</c>).</summary>
    public IReadOnlyDictionary<string, string> Colours { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets numbers by the backdrop's uniform name.</summary>
    public IReadOnlyDictionary<string, double> Numbers { get; init; } = new Dictionary<string, double>(StringComparer.Ordinal);

    /// <summary>Gets whether it changes nothing.</summary>
    [JsonIgnore]
    public bool IsEmpty => Speed is null && Colours.Count == 0 && Numbers.Count == 0;

    /// <inheritdoc />
    public bool Equals(BackdropSettings? other) =>
        other is not null
        && Speed == other.Speed
        && Same(Colours, other.Colours)
        && Same(Numbers, other.Numbers);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Speed, Colours.Count, Numbers.Count);

    static bool Same<T>(IReadOnlyDictionary<string, T> a, IReadOnlyDictionary<string, T> b) =>
        a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var value) && EqualityComparer<T>.Default.Equals(pair.Value, value));
}
