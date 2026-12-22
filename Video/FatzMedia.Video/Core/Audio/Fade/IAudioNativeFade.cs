namespace FatzMedia.Video.Core.Audio.Fade;

/// <summary>
/// Optional capability of an <see cref="IAudioFadeGainTarget"/>: it plays a whole envelope by itself, timed by the sound
/// device, instead of one linear ramp after the other timed by <see cref="AudioFadeRunner"/>.
/// </summary>
interface IAudioNativeFade
{
    /// <summary>
    /// Plays the envelope from <paramref name="startPosition"/> to its end over <paramref name="duration"/>. True when it got
    /// there; false when the session ended or <see cref="HoldFade"/> stopped it.
    /// </summary>
    /// <param name="session">The session from <see cref="IAudioFadeGainTarget.BeginFadeSession"/>.</param>
    /// <param name="envelope">The envelope.</param>
    /// <param name="duration">How long this takes, from the start position to the end.</param>
    /// <param name="startPosition">Where in the envelope to start.</param>
    /// <param name="fromCurrentGain">Start from the gain an interrupted fade reached, not at the envelope's own.</param>
    /// <returns>Null when it can't: the caller then plays the envelope ramp by ramp.</returns>
    Task<bool>? RunFade(int session, AudioFadeEnvelope envelope, TimeSpan duration, double startPosition, bool fromCurrentGain);

    /// <summary>Stops the session's fade and leaves the gain where it is.</summary>
    void HoldFade(int session);
}
