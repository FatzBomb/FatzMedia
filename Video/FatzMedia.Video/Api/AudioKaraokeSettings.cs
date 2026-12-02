#pragma warning disable IDE0130
namespace FatzMedia.Video;

/// <summary>
/// Which channel of a stereo track is heard, for karaoke multiplex (MPX) tracks: music alone on one
/// channel, music plus a guide vocal on the other. The names say which side of the <em>file</em> is
/// heard; the app decides which side holds the music.
/// </summary>
public enum AudioMpxMode
{
    /// <summary>Normal stereo: the file's left channel on the left speaker, its right channel on the right.</summary>
    Off = 0,

    /// <summary>The file's left channel on both speakers; its right channel is silent.</summary>
    LeftToBoth = 1,

    /// <summary>The file's right channel on both speakers; its left channel is silent.</summary>
    RightToBoth = 2,
}

/// <summary>
/// Balance, MPX channel select and vocal removal (FatzMedia.Audio's karaoke audio). The defaults
/// change nothing: <see cref="Default"/> plays the audio exactly as it is. Out-of-range values are
/// clamped; non-finite values use the defaults.
/// </summary>
public sealed record AudioKaraokeSettings
{
    /// <summary>Gets the default bass cutoff of vocal removal in Hz.</summary>
    public const double DefaultVocalBassHz = 150;

    /// <summary>Gets the highest bass cutoff of vocal removal in Hz.</summary>
    public const double MaximumVocalBassHz = 2000;

    /// <summary>Gets the settings that leave the audio as it is.</summary>
    public static AudioKaraokeSettings Default { get; } = new();

    /// <summary>
    /// Gets the stereo balance from -1 (left side only) to 1 (right side only); 0 leaves both sides as
    /// they are. Only the opposite side is turned down.
    /// </summary>
    public double Balance
    {
        get;
        init => field = double.IsFinite(value) ? Math.Clamp(value, -1, 1) : 0;
    }

    /// <summary>Gets which channel of the file is heard (MPX tracks).</summary>
    public AudioMpxMode Mpx
    {
        get;
        init => field = Enum.IsDefined(value) ? value : AudioMpxMode.Off;
    }

    /// <summary>
    /// Gets the vocal removal strength from 0 (off, the audio is bit for bit what it was) to 1: takes
    /// what sits in the middle of the stereo picture (usually the lead voice) out of ordinary stereo
    /// songs. Mono audio is not changed.
    /// </summary>
    public double VocalRemoval
    {
        get;
        init => field = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
    }

    /// <summary>Gets the frequency in Hz below which vocal removal leaves the audio alone (the bass), 0 to 2000.</summary>
    public double VocalBassHz
    {
        get;
        init => field = double.IsFinite(value) ? Math.Clamp(value, 0, MaximumVocalBassHz) : DefaultVocalBassHz;
    } = DefaultVocalBassHz;

    /// <summary>Gets whether any setting differs from <see cref="Default"/> in a way that changes the sound.</summary>
    public bool IsEffective => Balance != 0 || Mpx != AudioMpxMode.Off || VocalRemoval > 0;

    /// <inheritdoc />
    public bool Equals(AudioKaraokeSettings? other) =>
        other is not null && Balance == other.Balance && Mpx == other.Mpx && VocalRemoval == other.VocalRemoval && VocalBassHz == other.VocalBassHz;

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Balance, Mpx, VocalRemoval, VocalBassHz);
}
