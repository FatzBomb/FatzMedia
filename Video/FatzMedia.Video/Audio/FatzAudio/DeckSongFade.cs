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
        if (stream.State != Fa.StreamState.Playing || FatzAudioMappings.ToFadeCurve(envelope, startPosition) is not { } fade)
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
