namespace FatzMedia.Video;

/// <summary>
/// The player's live output levels: what its output device plays now, for a level meter. Linear, 1 = full scale,
/// measured over the last 50 ms after every gain stage (volume, fades, normalization, the limiter), so they follow
/// what is heard. Read them with <see cref="PlayerCore.TryGetAudioOutputLevels"/>.
/// </summary>
/// <param name="PeakLeft">The left channel's peak.</param>
/// <param name="PeakRight">The right channel's peak.</param>
/// <param name="RmsLeft">The left channel's RMS.</param>
/// <param name="RmsRight">The right channel's RMS.</param>
public readonly record struct AudioOutputLevels(float PeakLeft, float PeakRight, float RmsLeft, float RmsRight)
{
    /// <summary>Gets the louder channel's peak.</summary>
    public float Peak => Math.Max(PeakLeft, PeakRight);

    /// <summary>Gets the louder channel's RMS.</summary>
    public float Rms => Math.Max(RmsLeft, RmsRight);

    /// <summary>Gets whether every level is zero (nothing is audible).</summary>
    public bool IsSilent => PeakLeft <= 0 && PeakRight <= 0;
}
