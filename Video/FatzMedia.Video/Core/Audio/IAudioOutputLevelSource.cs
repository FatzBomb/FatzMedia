namespace FatzMedia.Video.Core.Audio;

/// <summary>
/// An audio engine that can measure what its output device plays now (every source the player sends to it: files,
/// archive entries, MIDI, video audio and soundtracks). Read from a host's UI timer: no allocation, and no lock the
/// engine holds while it opens or loads.
/// </summary>
interface IAudioOutputLevelSource
{
    /// <summary>Reads the output levels; false, with silence, when they cannot be read (disposed, no device).</summary>
    bool TryGetOutputLevels(out AudioOutputLevels levels);
}
