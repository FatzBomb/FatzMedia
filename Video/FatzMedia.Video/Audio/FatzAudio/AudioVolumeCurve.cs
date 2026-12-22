namespace FatzMedia.Video.Audio;

/// <summary>The shape of a volume move on a <see cref="FatzAudioMixerHost"/>.</summary>
public enum AudioVolumeCurve
{
    /// <summary>A straight line.</summary>
    Linear = 0,

    /// <summary>Equal power: two decks that change over with it keep their loudness.</summary>
    EqualPower = 1,

    /// <summary>Logarithmic: a fast start and a slow finish.</summary>
    Logarithmic = 2,

    /// <summary>Eased (smoothstep): a soft start and a soft end.</summary>
    SCurve = 3,
}
