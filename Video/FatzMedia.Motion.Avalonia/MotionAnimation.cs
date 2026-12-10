using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;
using SkiaSharp.Resources;
using SkiaSharp.Skottie;

namespace FatzMedia.Motion.Avalonia;

/// <summary>
/// One loaded Lottie animation, ready to draw at any time and size. <see cref="MotionView"/> loads and shows these;
/// a host can also draw one onto any Skia canvas with <see cref="Render"/>.
/// </summary>
/// <remarks>
/// <para>Reads a Lottie <c>.json</c> file (pictures it names are looked up beside it, or embedded as data) and a
/// dotLottie <c>.lottie</c> file (a zip: its first animation, with the pictures inside the zip).</para>
/// <para>Thread safety: <see cref="Render"/> and <see cref="Dispose"/> may be called from different threads (the
/// render thread draws while the UI thread replaces the animation); a disposed animation draws nothing.</para>
/// </remarks>
public sealed class MotionAnimation : IDisposable
{
    readonly Lock _lock = new();
    readonly Animation _animation;
    readonly ResourceProvider _resources;
    bool _disposed;

    MotionAnimation(Animation animation, ResourceProvider resources, string? sourcePath, IReadOnlyList<string> textKeys)
    {
        _animation = animation;
        _resources = resources;
        SourcePath = sourcePath;
        TextKeys = textKeys;
        Duration = animation.Duration;
        FrameRate = animation.Fps;
        Width = animation.Size.Width;
        Height = animation.Size.Height;
    }

    /// <summary>Gets the file this animation came from, or null when it was made from JSON text.</summary>
    public string? SourcePath { get; }

    /// <summary>Gets what the animation can take as text swaps: its text layers' names and the <c>{placeholders}</c> in their text (see <see cref="MotionText"/>).</summary>
    public IReadOnlyList<string> TextKeys { get; }

    /// <summary>Gets the length of one play.</summary>
    public TimeSpan Duration { get; }

    /// <summary>Gets the frame rate the animation was made at (it is drawn at the screen's own rate).</summary>
    public double FrameRate { get; }

    /// <summary>Gets the width the animation was designed at; it scales to any size.</summary>
    public double Width { get; }

    /// <summary>Gets the height the animation was designed at; it scales to any size.</summary>
    public double Height { get; }

    /// <summary>Loads a <c>.json</c> or <c>.lottie</c> file.</summary>
    /// <param name="path">The animation file.</param>
    /// <param name="textSwaps">Words to put into the animation's text layers (see <see cref="MotionText"/>); null for none.</param>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file is not an animation this player can read.</exception>
    public static MotionAnimation Load(string path, IReadOnlyDictionary<string, string>? textSwaps = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("The animation file was not found.", fullPath);

        if (IsDotLottie(fullPath))
            return Create(ReadDotLottie(fullPath), resourceFolder: null, textSwaps, fullPath);

        return Create(File.ReadAllText(fullPath), Path.GetDirectoryName(fullPath), textSwaps, fullPath);
    }

    /// <summary>Loads a file on a background thread (reading a large animation can take tens of milliseconds).</summary>
    /// <param name="path">The animation file.</param>
    /// <param name="textSwaps">Words to put into the animation's text layers (see <see cref="MotionText"/>); null for none.</param>
    /// <param name="cancellationToken">Cancels before the load starts.</param>
    public static Task<MotionAnimation> LoadAsync(string path, IReadOnlyDictionary<string, string>? textSwaps = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Load(path, textSwaps), cancellationToken);

    /// <summary>Makes an animation from Lottie JSON text.</summary>
    /// <param name="json">The Lottie JSON.</param>
    /// <param name="resourceFolder">The folder that pictures named in the animation are read from; null when it has none or embeds them.</param>
    /// <param name="textSwaps">Words to put into the animation's text layers (see <see cref="MotionText"/>); null for none.</param>
    /// <exception cref="InvalidDataException">The text is not an animation this player can read.</exception>
    public static MotionAnimation FromJson(string json, string? resourceFolder = null, IReadOnlyDictionary<string, string>? textSwaps = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Create(json, resourceFolder, textSwaps, sourcePath: null);
    }

    /// <summary>Draws the animation as it is at <paramref name="time"/>, scaled to fill <paramref name="target"/>.</summary>
    /// <param name="canvas">The canvas to draw on.</param>
    /// <param name="target">Where to draw, in the canvas's units; the caller keeps the proportions (see <see cref="MotionView.Stretch"/>).</param>
    /// <param name="time">The time from the start of the animation; clamped to the animation's length.</param>
    public void Render(SKCanvas canvas, SKRect target, TimeSpan time)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        lock (_lock)
        {
            if (_disposed)
                return;
            _animation.SeekFrameTime(ClampTime(time, Duration).TotalSeconds);
            _animation.Render(canvas, target);
        }
    }

    /// <summary>Releases the animation; drawing it afterwards does nothing.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _animation.Dispose();
            _resources.Dispose();
        }
    }

    /// <summary>
    /// Clamps a play time into the animation. The end itself is out of range in Lottie (a layer's out point is the
    /// first frame it is gone), so the last moment shown is just before it: the final picture stays up.
    /// </summary>
    internal static TimeSpan ClampTime(TimeSpan time, TimeSpan duration)
    {
        if (time <= TimeSpan.Zero || duration <= TimeSpan.Zero)
            return TimeSpan.Zero;
        var last = duration - TimeSpan.FromMilliseconds(1);
        return time < last ? time : (last > TimeSpan.Zero ? last : TimeSpan.Zero);
    }

    static MotionAnimation Create(string json, string? resourceFolder, IReadOnlyDictionary<string, string>? textSwaps, string? sourcePath)
    {
        var root = MotionText.Parse(json);
        var textKeys = MotionText.FindKeys(root);
        if (textSwaps is { Count: > 0 } && MotionText.Apply(root, textSwaps))
            json = root.ToJsonString();

        var resources = CreateResources(resourceFolder);
        try
        {
            using var builder = Animation.CreateBuilder(AnimationBuilderFlags.None);
            builder.SetResourceProvider(resources);
            builder.SetFontManager(SKFontManager.Default);
            using var data = SKData.CreateCopy(Encoding.UTF8.GetBytes(json));
            var animation = builder.Build(data)
                ?? throw new InvalidDataException(
                    $"Not a Lottie animation this player can read{(sourcePath is null ? "." : $": {Path.GetFileName(sourcePath)}")}");
            return new MotionAnimation(animation, resources, sourcePath, textKeys);
        }
        catch
        {
            resources.Dispose();
            throw;
        }
    }

    // Pictures embedded as data, then (when the animation came from a file) pictures beside the file; each read once.
    static CachingResourceProvider CreateResources(string? resourceFolder)
    {
        ResourceProvider provider = resourceFolder is null
            ? new DataUriResourceProvider(preDecode: true)
            : new DataUriResourceProvider(new FileResourceProvider(resourceFolder, preDecode: true), preDecode: true);
        return new CachingResourceProvider(provider);
    }

    static bool IsDotLottie(string path)
    {
        if (path.EndsWith(".lottie", StringComparison.OrdinalIgnoreCase))
            return true;
        // A zip saved under another name ("PK" signature).
        Span<byte> signature = stackalloc byte[2];
        using var stream = File.OpenRead(path);
        return stream.Read(signature) == 2 && signature[0] == (byte)'P' && signature[1] == (byte)'K';
    }

    /// <summary>
    /// Reads the first animation of a dotLottie file (versions 1 and 2) and embeds the pictures it uses from the zip
    /// as data, so nothing has to be unpacked to disk.
    /// </summary>
    internal static string ReadDotLottie(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = FindAnimationEntry(zip)
                ?? throw new InvalidDataException($"The .lottie file has no animation in it: {Path.GetFileName(path)}");

            var root = MotionText.Parse(ReadText(entry));
            EmbedPictures(root, zip);
            return root.ToJsonString();
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"The .lottie file could not be read: {ex.Message}", ex);
        }
    }

    static ZipArchiveEntry? FindAnimationEntry(ZipArchive zip)
    {
        // manifest.json names the animations; the first one plays.
        if (zip.GetEntry("manifest.json") is { } manifestEntry
            && MotionText.Parse(ReadText(manifestEntry))["animations"] is JsonArray animations
            && animations.FirstOrDefault() is JsonObject first
            && first["id"]?.GetValueKind() == JsonValueKind.String)
        {
            var id = first["id"]!.GetValue<string>();
            var named = zip.GetEntry($"animations/{id}.json") ?? zip.GetEntry($"a/{id}.json");
            if (named is not null)
                return named;
        }

        return zip.Entries
            .Where(e => (e.FullName.StartsWith("animations/", StringComparison.Ordinal) || e.FullName.StartsWith("a/", StringComparison.Ordinal))
                && e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    static void EmbedPictures(JsonObject root, ZipArchive zip)
    {
        if (root["assets"] is not JsonArray assets)
            return;

        foreach (var asset in assets.OfType<JsonObject>())
        {
            if (asset["p"]?.GetValueKind() != JsonValueKind.String)
                continue;
            var file = asset["p"]!.GetValue<string>();
            if (file.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var folder = asset["u"]?.GetValueKind() == JsonValueKind.String ? asset["u"]!.GetValue<string>() : string.Empty;
            var entry = zip.GetEntry((folder + file).TrimStart('/'))
                ?? zip.GetEntry("images/" + file)
                ?? zip.GetEntry("i/" + file);
            if (entry is null)
                continue;

            using var stream = entry.Open();
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            asset["u"] = string.Empty;
            asset["p"] = $"data:{MimeType(file)};base64,{Convert.ToBase64String(bytes.GetBuffer(), 0, (int)bytes.Length)}";
            asset["e"] = 1;
        }
    }

    static string MimeType(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".svg" => "image/svg+xml",
        _ => "image/png",
    };

    static string ReadText(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
