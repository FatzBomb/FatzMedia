using FatzMedia.Video.Core.Abstractions;

namespace FatzMedia.Video.Core.Files;

public sealed class FileTree : IDisposable
{
    public FileType Type { get; internal set; } = FileType.Unsupported;
    public string? SourcePath { get; internal set; }

    // Direct file paths (non-archive scenarios)
    public string? AudioPath { get; internal set; }
    public string? CdgPath { get; internal set; }
    public string? VideoPath { get; internal set; }
    public string? SubtitlePath { get; internal set; }
    public string? ImagePath { get; internal set; }

    // Archive context and first-matched entries
    internal IArchiveHandle? ArchiveHandle { get; set; }
    internal IArchiveEntryInfo? AudioEntry { get; set; }
    internal IArchiveEntryInfo? CdgEntry { get; set; }
    internal IArchiveEntryInfo? VideoEntry { get; set; }
    internal IArchiveEntryInfo? ImageEntry { get; set; }

    public bool IsArchive => ArchiveHandle != null;

    public void Dispose()
    {
        try { ArchiveHandle?.Dispose(); } catch { }
        ArchiveHandle = null;
    }
}

public static class FileTreeBuilder
{
    public static FileTree GetFileTree(string path, IArchiveService archiveService, bool searchArchive = true, bool searchCompanionFile = true)
    {
        var tree = new FileTree { SourcePath = path };
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            tree.Type = FileType.FileNotFound;
            return tree;
        }

        var ext = Path.GetExtension(path);
        if (FileTypes.Has(FileTypes.Archive, ext))
        {
            if (!searchArchive)
            {
                tree.Type = FileType.Archive;
                return tree;
            }

            var handle = archiveService.Open(path);
            tree.ArchiveHandle = handle;

            var firstAudio = (IArchiveEntryInfo?)null;
            var firstCdg = (IArchiveEntryInfo?)null;
            var firstVideo = (IArchiveEntryInfo?)null;
            var firstImage = (IArchiveEntryInfo?)null;

            var audioByBase = new Dictionary<string, IArchiveEntryInfo>(StringComparer.OrdinalIgnoreCase);
            var cdgByBase = new Dictionary<string, IArchiveEntryInfo>(StringComparer.OrdinalIgnoreCase);

            foreach (var e in handle.Entries)
            {
                var key = e.Key;
                if (string.IsNullOrEmpty(key)) continue;
                var eExt = Path.GetExtension(key);
                if (string.IsNullOrEmpty(eExt)) continue;

                if (firstVideo == null && FileTypes.Has(FileTypes.Video, eExt)) firstVideo = e;
                if (firstImage == null && FileTypes.Has(FileTypes.Image, eExt)) firstImage = e;

                // Audio the audio engine decodes, or the FFmpeg fallback (as for loose files); an
                // entry the engine decodes is preferred over one only FFmpeg does.
                var engineAudio = FileTypes.Has(FileTypes.Audio, eExt);
                if (FileTypes.IsPlayableAudio(key))
                {
                    if (firstAudio == null || (engineAudio && !FileTypes.IsAudio(firstAudio.Key))) firstAudio = e;
                    var b = Path.GetFileNameWithoutExtension(key);
                    if (!string.IsNullOrWhiteSpace(b) && (!audioByBase.TryGetValue(b, out var earlier) || (engineAudio && !FileTypes.IsAudio(earlier.Key))))
                        audioByBase[b] = e;
                }
                else if (FileTypes.Has(FileTypes.Cdg, eExt))
                {
                    firstCdg ??= e;
                    var b = Path.GetFileNameWithoutExtension(key);
                    if (!string.IsNullOrWhiteSpace(b) && !cdgByBase.ContainsKey(b)) cdgByBase[b] = e;
                }
            }

            IArchiveEntryInfo? pairedAudio = null, pairedCdg = null;
            foreach ((var b, var cdg) in cdgByBase)
            {
                if (audioByBase.TryGetValue(b, out var aud)) { pairedAudio = aud; pairedCdg = cdg; break; }
            }

            if (pairedAudio != null && pairedCdg != null)
            {
                tree.AudioEntry = pairedAudio;
                tree.CdgEntry = pairedCdg;
                tree.VideoEntry = firstVideo;
                tree.ImageEntry = firstImage;
                tree.Type = FileType.AudioCdgArchive;
                return tree;
            }

            if (firstAudio != null)
            {
                tree.AudioEntry = firstAudio;
                tree.VideoEntry = firstVideo;
                tree.ImageEntry = firstImage;
                tree.Type = FileType.AudioArchive;
                return tree;
            }
            if (firstCdg != null)
            {
                tree.CdgEntry = firstCdg;
                tree.VideoEntry = firstVideo;
                tree.ImageEntry = firstImage;
                tree.Type = FileType.CdgArchive;
                return tree;
            }
            if (firstVideo != null)
            {
                tree.VideoEntry = firstVideo;
                tree.ImageEntry = firstImage;
                tree.Type = FileType.VideoArchive;
                return tree;
            }

            tree.Type = FileType.UnsupportedArchive;
            return tree;
        }

        // Non-archive file
        if (FileTypes.Has(FileTypes.Video, ext))
        {
            tree.VideoPath = path;
            if (searchCompanionFile)
            {
                foreach (var extension in FileTypes.Snapshot(FileTypes.Subtitle))
                {
                    var subtitlePath = Path.ChangeExtension(path, extension);
                    if (File.Exists(subtitlePath))
                    {
                        tree.SubtitlePath = subtitlePath;
                        tree.Type = FileType.VideoSubtitle;
                        return tree;
                    }
                }
            }

            tree.Type = FileType.Video;
            return tree;
        }
        if (FileTypes.Has(FileTypes.Image, ext))
        {
            tree.ImagePath = path;
            tree.Type = FileType.Image;
            return tree;
        }
        if (FileTypes.IsPlayableAudio(path))
        {
            tree.AudioPath = path;
            if (searchCompanionFile)
            {
                var cdgPath = Path.ChangeExtension(path, ".cdg");
                if (File.Exists(cdgPath))
                {
                    tree.CdgPath = cdgPath;
                    tree.Type = FileType.AudioCdg;
                    return tree;
                }
            }
            tree.Type = FileType.Audio;
            return tree;
        }
        if (FileTypes.Has(FileTypes.Cdg, ext))
        {
            tree.CdgPath = path;
            if (searchCompanionFile)
            {
                // find first existing audio companion by trying known audio extensions
                var engineAudio = FileTypes.Snapshot(FileTypes.Audio);
                foreach (var aExt in engineAudio.Concat(FileTypes.Snapshot(FileTypes.FfmpegAudio).Except(engineAudio, StringComparer.OrdinalIgnoreCase)))
                {
                    var audioPath = Path.ChangeExtension(path, aExt);
                    if (File.Exists(audioPath))
                    {
                        tree.AudioPath = audioPath;
                        tree.Type = FileType.AudioCdg;
                        return tree;
                    }
                }
            }
            tree.Type = FileType.Cdg;
            return tree;
        }

        tree.Type = FileType.Unsupported;
        return tree;
    }
}
