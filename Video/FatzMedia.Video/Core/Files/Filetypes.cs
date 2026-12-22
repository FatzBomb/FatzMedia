namespace FatzMedia.Video.Core.Files;

public enum FileType { Unsupported, FileNotFound, Audio, AudioCdg, Video, VideoSubtitle, Archive, Image, Cdg, AudioArchive, VideoArchive, CdgArchive, AudioCdgArchive, UnsupportedArchive }

/// <summary>
/// Accepted extensions grouped by kind. Kept minimal and aligned with bundled codecs/plugins.
/// Also provides helpers to detect media kinds by extension.
/// </summary>
/// <remarks>
/// The sets are shared by every player in the process and are filled while players are built. The methods here are safe
/// to call from any thread at any time. The sets themselves are not: change or enumerate one directly only before the
/// first player is created, and register video extensions with <see cref="RegisterVideo"/>.
/// </remarks>
public static class FileTypes
{
    // Guards the contents of every set below. Nothing else is called or locked while it is held.
    static readonly Lock Gate = new();

    public static readonly HashSet<string> Audio = new(StringComparer.OrdinalIgnoreCase);
    public static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Audio-only extensions FFmpeg can decode. Filled by <see cref="RegisterFfmpegAudio"/> once
    /// FFmpeg loads. Extensions also in <see cref="Audio"/> are decoded by the audio engine; the rest
    /// are decoded by FFmpeg and played through the same engine (Stage 033A).
    /// </summary>
    public static readonly HashSet<string> FfmpegAudio = new(StringComparer.OrdinalIgnoreCase);
    public static readonly HashSet<string> Archive = new(StringComparer.OrdinalIgnoreCase) { ".7z", ".rar", ".zip", ".tar", ".gz", ".bz2", ".xz", ".tgz", ".tbz2" };
    public static readonly HashSet<string> Image = new(StringComparer.OrdinalIgnoreCase) { ".bmp", ".gif", ".jpg", ".jpeg", ".png", ".tif", ".tiff" }; //.webp
    public static readonly HashSet<string> Cdg = new(StringComparer.OrdinalIgnoreCase) { ".cdg" };
    // Text subtitle MVP formats. Bitmap subtitle formats remain unsupported.
    public static readonly HashSet<string> Subtitle = new(StringComparer.OrdinalIgnoreCase) { ".srt", ".ass", ".ssa" };

    public static bool IsAudio(string filename) => Has(Audio, Path.GetExtension(filename));

    /// <summary>True when the audio engine or the FFmpeg fallback can play the audio file.</summary>
    public static bool IsPlayableAudio(string filename)
    {
        var extension = Path.GetExtension(filename);
        return Has(Audio, extension) || Has(FfmpegAudio, extension);
    }

    /// <summary>
    /// Registers the FFmpeg fallback audio extensions. Platform packages call this after the
    /// FFmpeg libraries load successfully.
    /// </summary>
    public static void RegisterFfmpegAudio() => Add(FfmpegAudio, FfmpegAudioExtensions);

    /// <summary>
    /// Registers video extensions (with their dot). Platform packages call this after the FFmpeg libraries load
    /// successfully.
    /// </summary>
    /// <param name="extensions">The extensions, such as <c>.mp4</c>; those already registered are skipped.</param>
    public static void RegisterVideo(IEnumerable<string> extensions) => Add(Video, extensions);

    /// <summary>Whether one of the sets has the extension.</summary>
    internal static bool Has(HashSet<string> set, string extension)
    {
        lock (Gate)
            return set.Contains(extension);
    }

    /// <summary>A copy of one of the sets as it is now, to enumerate: another player may be registering types.</summary>
    internal static HashSet<string> Snapshot(HashSet<string> set)
    {
        lock (Gate)
            return new HashSet<string>(set, set.Comparer);
    }

    /// <summary>Adds an extension to one of the sets; false when it was there.</summary>
    internal static bool Add(HashSet<string> set, string extension)
    {
        lock (Gate)
            return set.Add(extension);
    }

    /// <summary>Adds extensions to one of the sets.</summary>
    internal static void Add(HashSet<string> set, IEnumerable<string> extensions)
    {
        string[] added = [.. extensions]; // a lazy sequence runs before the lock
        lock (Gate)
            set.UnionWith(added);
    }

    /// <summary>Takes an extension out of one of the sets (tests); false when it was not there.</summary>
    internal static bool Remove(HashSet<string> set, string extension)
    {
        lock (Gate)
            return set.Remove(extension);
    }

    internal static IReadOnlyList<string> FfmpegAudioExtensions { get; } =
    [
        ".aac", ".ac3", ".aif", ".aifc", ".aiff", ".alac", ".amr", ".ape", ".au", ".caf", ".dff", ".dsf", ".dts",
        ".eac3", ".flac", ".m4a", ".m4b", ".m4r", ".mka", ".mp2", ".mp3", ".mpc", ".oga", ".ogg", ".opus", ".spx",
        ".tak", ".tta", ".w64", ".wav", ".wma", ".wv",
    ];
    public static bool IsVideo(string filename) => Has(Video, Path.GetExtension(filename));
    public static bool IsArchive(string filename) => Has(Archive, Path.GetExtension(filename));
    public static bool IsImage(string filename) => Has(Image, Path.GetExtension(filename));
    public static bool IsCdg(string filename) => Has(Cdg, Path.GetExtension(filename));
    public static bool IsSubtitle(string filename) => Has(Subtitle, Path.GetExtension(filename));
}
