using FatzMedia.Video.Core.Audio;

namespace FatzMedia.Video;

public partial class PlayerCore
{
    /// <summary>
    /// Gives the loaded song the beat grid the application already has for it, for beat sync, beat loops and beat-aligned
    /// mixes on a mixer deck. It belongs to the loaded song: set it after each load (also after <c>Reset</c>).
    /// </summary>
    /// <param name="grid">The grid; <see langword="null"/> removes it (a MIDI song then has its file's own again).</param>
    /// <returns>
    /// False when no song with sound is loaded, the audio engine takes no grids, or the grid is not valid (a warning
    /// diagnostic says why).
    /// </returns>
    /// <example>
    /// <code>
    /// if (await player.LoadAsync(song.Path))
    ///     player.SetBeatGrid(new AudioBeatGrid { Bpm = song.Bpm, FirstBeat = song.FirstBeat });
    /// </code>
    /// </example>
    public bool SetBeatGrid(AudioBeatGrid? grid)
    {
        using var diagnosticOwner = DiagnosticRouter.EnterOwner(this);
        return !_disposed && HasAudio && _mediaEngine.Audio is IAudioBeatGridHost host && host.SetBeatGrid(grid);
    }
}
