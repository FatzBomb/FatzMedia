using FatzMedia.Video.Core.Abstractions;
using FatzMedia.Video.Core.Audio;
using Microsoft.Extensions.DependencyInjection;

namespace FatzMedia.Video;

public partial class PlayerCore
{
    // The session graph's engine when it can measure its output; null without one, while a rebuild frees the graph,
    // and after Dispose. Read without a lock from the host's UI timer.
    volatile IAudioOutputLevelSource? _outputLevelSource;

    /// <summary>
    /// Reads the player's live output levels for a level meter: everything its audio engine plays (audio files, archive
    /// entries, MIDI and KAR, CD+G songs, video soundtracks), after volume, fades and normalization. Cheap enough to
    /// call 10-30 times a second from the UI thread: it allocates nothing and never waits for a load.
    /// A player on a mixer deck (<c>FatzAudioMixerDeck</c>) reads its deck: after its own volume, fades and normalization,
    /// before the mixer's master volume and limiter, and without the other deck.
    /// </summary>
    /// <param name="levels">The levels; silence when nothing plays (stopped, paused, between songs) or on false.</param>
    /// <returns>
    /// False when there is nothing to measure: no audio engine (Background mode, the engine did not start, a host's
    /// own engine), during a rebuild, or after <see cref="Dispose()"/>. The first read starts measuring, so it reads silence.
    /// </returns>
    public bool TryGetAudioOutputLevels(out AudioOutputLevels levels)
    {
        if (!_disposed && _outputLevelSource is { } source && source.TryGetOutputLevels(out levels))
            return true;

        levels = default;
        return false;
    }

    void AttachOutputLevelSource() =>
        _outputLevelSource = _serviceProvider.GetService<IAudioEngine>() as IAudioOutputLevelSource;

    void DetachOutputLevelSource() => _outputLevelSource = null;
}
