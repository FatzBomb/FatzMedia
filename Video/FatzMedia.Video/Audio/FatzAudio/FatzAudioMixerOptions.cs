namespace FatzMedia.Video.Audio;

/// <summary>Where the headphones of a <see cref="FatzAudioMixerHost"/> are.</summary>
public enum AudioMixerCueMode
{
    /// <summary>No headphones.</summary>
    None = 0,

    /// <summary>Channels 3 and 4 of the room's device (DJ controllers and many USB interfaces have four outputs).</summary>
    Channels34 = 1,

    /// <summary>A Y-cable on the room's device: the room in mono on the left, the headphones in mono on the right.</summary>
    SplitCable = 2,

    /// <summary>A device of their own, <see cref="FatzAudioMixerOptions.CueDeviceId"/>.</summary>
    SecondDevice = 3,
}

/// <summary>Where a <see cref="FatzAudioMixerDeck"/> is heard.</summary>
public enum AudioMixerDeckRoute
{
    /// <summary>In the room only, at the deck's volume.</summary>
    Room = 0,

    /// <summary>In the room at the deck's volume, and in the headphones, whatever that volume is.</summary>
    RoomAndCue = 1,

    /// <summary>In the headphones only: the deck's fader is held down, whatever volume the player sets.</summary>
    CueOnly = 2,
}

/// <summary>How small the output buffers of a <see cref="FatzAudioMixerHost"/> are.</summary>
public enum AudioMixerLatencyMode
{
    /// <summary>The buffer every player without a mixer uses.</summary>
    Normal = 0,

    /// <summary>The smallest shared buffer the system gives.</summary>
    Low = 1,

    /// <summary>Windows only: the device is taken from every other application, for the smallest buffer there is.</summary>
    Exclusive = 2,
}

/// <summary>What a <see cref="FatzAudioMixerHost"/> is made with.</summary>
public sealed class FatzAudioMixerOptions
{
    /// <summary>
    /// Gets the device the room hears: an <see cref="AudioOutputDeviceInfo.Id"/> from
    /// <see cref="FatzAudioOutputDevices.Enumerate"/> or a device name (case ignored); <see langword="null"/> is the
    /// device that is the system default when the mixer opens. The mixer then stays on that device, also when the
    /// system default changes.
    /// </summary>
    public string? OutputDeviceId { get; init; }

    /// <summary>Gets where the headphones are; <see cref="AudioMixerCueMode.None"/> by default.</summary>
    public AudioMixerCueMode CueMode { get; init; }

    /// <summary>
    /// Gets the headphones of <see cref="AudioMixerCueMode.SecondDevice"/>, named as <see cref="OutputDeviceId"/> is. When
    /// they are missing, or are the room's own device, the mixer opens without them
    /// (<see cref="FatzAudioMixerHost.CueProblem"/>). <see langword="null"/> is no headphones, never the system default:
    /// <see cref="FatzAudioMixerHost.TrySetCueDevice"/> opens some later.
    /// </summary>
    public string? CueDeviceId { get; init; }

    /// <summary>Gets the size of the output buffers; <see cref="AudioMixerLatencyMode.Normal"/> by default.</summary>
    public AudioMixerLatencyMode LatencyMode { get; init; }

    /// <summary>
    /// Gets the loudness target, limiter ceiling and cache folder of every song on the mixer. They replace the
    /// <c>Normalization</c> of the configuration of a player on a deck.
    /// </summary>
    public NormalizationOptions Normalization { get; init; }

    /// <summary>
    /// For automated tests: made-up devices that make no sound, in place of the system's. <see langword="null"/>, the
    /// default, is the real ones.
    /// </summary>
    public SimulatedAudioDevices? SimulatedDevices { get; init; }
}

/// <summary>One of the two outputs of a <see cref="FatzAudioMixerHost"/>.</summary>
public enum AudioMixerOutput
{
    /// <summary>What the room hears.</summary>
    Master = 0,

    /// <summary>The headphones.</summary>
    Cue = 1,
}

/// <summary>What happened to an output's device (<see cref="FatzAudioMixerHost.DeviceChanged"/>).</summary>
public enum AudioMixerDeviceChange
{
    /// <summary>The device went away. The output is silent, and nothing plays on another device instead.</summary>
    Lost = 0,

    /// <summary>
    /// The chosen device is there to be opened (again). Nothing was opened: call
    /// <see cref="FatzAudioMixerHost.TryReopenOutput"/> or <see cref="FatzAudioMixerHost.TryReopenCue"/>.
    /// </summary>
    Returned = 1,

    /// <summary>The output plays on its device (again), or on another one the application chose.</summary>
    Opened = 2,

    /// <summary>The mixer opened without its headphones; the room plays. Raised to the first handler added.</summary>
    Unavailable = 3,
}

/// <summary>An output of a <see cref="FatzAudioMixerHost"/> lost its device, can have it back, or has it.</summary>
public sealed class AudioMixerDeviceEventArgs : EventArgs
{
    internal AudioMixerDeviceEventArgs(AudioMixerOutput output, AudioMixerDeviceChange change, string? deviceId, string? deviceName, string message)
    {
        Output = output;
        Change = change;
        DeviceId = deviceId;
        DeviceName = deviceName;
        Message = message;
    }

    /// <summary>Gets which output it is about.</summary>
    public AudioMixerOutput Output { get; }

    /// <summary>Gets what happened.</summary>
    public AudioMixerDeviceChange Change { get; }

    /// <summary>Gets the chosen device's id, when known.</summary>
    public string? DeviceId { get; }

    /// <summary>Gets the chosen device's name, when known.</summary>
    public string? DeviceName { get; }

    /// <summary>Gets a sentence to show or log.</summary>
    public string Message { get; }
}
