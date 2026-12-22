using FatzMedia.Video.Core.Audio.Fade;
using Fa = global::FatzMedia.Audio;

namespace FatzMedia.Video.Audio;

/// <summary>
/// A player's fade (<see cref="IAudioNativeFade"/>) on the song of a mixer deck: the whole envelope as one FatzAudio ramp of
/// the stream's volume, so no timer of ours is in it. The owner calls it under the lock that guards the stream.
/// </summary>
sealed class DeckSongFade
{
    TaskCompletionSource<bool>? _run;

    /// <summary>
    /// Starts the fade; null when one ramp can't play the envelope, or nothing plays: the ramp would wait for the song, and a
    /// fade takes its time without one too.
    /// </summary>
    public Task<bool>? Start(Fa.AudioStream stream, AudioFadeEnvelope envelope, TimeSpan duration, double startPosition, bool fromCurrentGain)
    {
        End();
        // Buffering is a song that plays and is out of sound for a moment (a video's, often): the ramp waits for it.
        if (stream.State is not (Fa.StreamState.Playing or Fa.StreamState.Buffering) || FatzAudioMappings.ToFadeCurve(envelope, startPosition) is not { } fade)
            return null;

        if (!fromCurrentGain)
            stream.Volume = fade.From;
        var run = _run = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // FatzAudio's task also ends when something replaces the ramp; End has then come first.
        _ = stream.RampAsync(Fa.AudioParameter.Volume, fade.To, duration, fade.Curve).ContinueWith(
            done => run.TrySetResult(done.IsCompletedSuccessfully),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
        return run.Task;
    }

    /// <summary>
    /// The song ran out (or wrapped) under the fade: it has had all the sound there was, so it counts as done, as the timed
    /// ramps do. Call before the session ends.
    /// </summary>
    public void Finish()
    {
        _ = _run?.TrySetResult(true);
        _run = null;
    }

    /// <summary>Leaves the gain where the running fade has got to.</summary>
    public void Hold(Fa.AudioStream stream)
    {
        if (_run is null or { Task.IsCompleted: true })
            return;

        End();
        stream.Volume = stream.Volume;
    }

    /// <summary>The running fade is over before its end: whatever calls this sets the gain next.</summary>
    public void End()
    {
        _ = _run?.TrySetResult(false);
        _run = null;
    }
}
