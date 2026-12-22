namespace FatzMedia.Video.Core.Audio;

/// <summary>Audio-engine capability: the open song can be given its beat grid.</summary>
interface IAudioBeatGridHost
{
    /// <summary>Sets the open song's grid, or removes it (null). False without a song, or when the grid was refused.</summary>
    bool SetBeatGrid(AudioBeatGrid? grid);
}
