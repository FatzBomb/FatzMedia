using FatzMedia.Video.Core.Abstractions;

namespace FatzMedia.Video.Core.Configuration;


/// <summary>
/// Video decoding methods available for MediaPlayer instances.
/// Auto is recommended - it automatically selects the best available method.
/// </summary>
public enum VideoDecodingMethod
{
    /// <summary>
    /// Automatically detect and use the best available method (GPU > CPU).
    /// This is the recommended setting for best quality and performance.
    /// </summary>
    Auto,

    /// <summary>
    /// Force hardware-accelerated video decoding (D3D11VA/D3D12VA/DXVA2 where available).
    /// Falls back to software if hardware acceleration fails.
    /// </summary>
    Hardware,

    /// <summary>
    /// Force CPU-based software video decoding.
    /// Always available but uses more CPU resources.
    /// </summary>
    Software
}

/// <summary>
/// Whether the sound of a player with an explicit <see cref="MediaPlayerConfiguration.AudioOutputDeviceId"/> may go to
/// another device: when the device is missing at creation, and when it goes away later. Has no effect on a player that
/// plays on the system default (no device id).
/// </summary>
public enum AudioOutputFallbackMode
{
    /// <summary>
    /// Fall back to the system primary/default audio device: at creation when the requested device is missing (with a
    /// warning), and when it goes away while the player lives (the sound moves to the default at once, and back when the
    /// device returns, unless the user chose another default meanwhile).
    /// </summary>
    FallbackToPrimary = 0,

    /// <summary>
    /// Never route the sound to a different output device. Creation fails when the requested device is missing. When
    /// it goes away later (or the system moves the output), the output goes silent at once and stops; nothing is
    /// rerouted, and the player raises <see cref="IPlayerSession.AudioDeviceChanged"/> with
    /// <see cref="AudioDeviceChangeKind.Unrecoverable"/>. The player stays stopped, even when the device
    /// returns: play is refused from then on, so create a new player to play again. For a headphone preview (CUE) that the
    /// room must never hear. A device listed with an empty id (Android's only device, the default under another name)
    /// opens as with <see cref="FallbackToPrimary"/>. On iOS any route change stops the output, even one that keeps the
    /// same device.
    /// </summary>
    NoFallback = 1,
}

/// <summary>
/// Immutable configuration for a MediaPlayer instance.
/// These settings are determined at creation time and cannot be changed during playback.
/// This ensures consistent performance and avoids mid-stream resource switching.
/// </summary>
public readonly record struct MediaPlayerConfiguration
{
    /// <summary>
    /// Video decoding method for this MediaPlayer instance.
    /// </summary>
    public VideoDecodingMethod VideoDecoding { get; init; }

    /// <summary>
    /// Whether useful state-change and warning logging is enabled for this instance.
    /// This is intended to show backend changes, decode fallbacks, surface creation, seek recovery,
    /// and other information that helps diagnose playback without flooding the debug output.
    /// </summary>
    public bool EnableLogging { get; init; }

    /// <summary>
    /// Whether periodic performance summaries are written. Enable this while comparing presentation
    /// modes or diagnosing stutter. Routine decoder, renderer, and presentation-loop counters use
    /// this flag instead of the general logging flag.
    /// </summary>
    public bool EnablePerformanceLogging { get; init; }

    /// <summary>
    /// Enables very noisy diagnostic details such as decoder candidate dumps, individual FFmpeg packet
    /// errors, host callback cadence, and seek preview details. Leave false for normal debugging.
    /// </summary>
    public bool EnableVerboseLogging { get; init; }

    /// <summary>
    /// Initial presentation lead, measured in display refresh intervals. The pipeline now treats this
    /// as the starting point for an adaptive controller rather than a fixed forever value. It nudges
    /// the active lead up when frames arrive late or are dropped, and nudges it down if playback is
    /// consistently early. Use 0.75 as the normal default for 23.976/24fps material on 60Hz displays.
    /// </summary>
    public double PresentationLeadRefreshIntervals { get; init; }

    /// <summary>
    /// The output device: a device id from <c>FatzAudioOutputDevices.Enumerate()</c>
    /// (<see cref="AudioOutputDeviceInfo.Id"/>) or its name (case ignored); <see langword="null"/>, the default,
    /// plays on the system default and follows it. An explicit device that goes away moves the sound to the default
    /// at once, and back when the device returns (unless the user chose another default meanwhile); with
    /// <see cref="AudioOutputFallbackMode.NoFallback"/> it stops instead. A creation-time
    /// choice: to change devices, create a new player.
    /// </summary>
    public string? AudioOutputDeviceId { get; init; }

    /// <summary>
    /// Whether the sound of an explicit <see cref="AudioOutputDeviceId"/> may go to the system default: when the device
    /// is missing at creation, and when it goes away later (<see cref="AudioOutputFallbackMode"/>).
    /// </summary>
    public AudioOutputFallbackMode AudioOutputFallbackMode { get; init; }

    /// <summary>
    /// Visual style used for Core-rendered text subtitles. This is fixed for the player instance;
    /// create a new player to apply a different style.
    /// </summary>
    public SubtitleTextStyle SubtitleStyle { get; init; }

    /// <summary>
    /// Visual style used for MIDI/KAR lyrics, including the independent sung-text wipe colors.
    /// </summary>
    public KaraokeTextStyle KaraokeStyle { get; init; }

    /// <summary>
    /// Path to a MIDI soundfont (.sf2 or .dls) to use for MIDI synthesis. When set, this path
    /// is used regardless of any auto-detected system soundfont. When null/empty, the engine
    /// auto-detects a suitable soundfont (e.g. Windows GS Wavetable gm.dls, or bundled fallback).
    /// </summary>
    public string? MidiSoundfontPath { get; init; }

    /// <summary>
    /// Whether pitch returns to the neutral value of 0 after each successful media load.
    /// </summary>
    public bool ResetPitchOnMediaLoad { get; init; }

    /// <summary>
    /// Whether tempo returns to the neutral value of 100 after each successful media load.
    /// </summary>
    public bool ResetTempoOnMediaLoad { get; init; }

    /// <summary>
    /// Configures optional leading and trailing silence trimming for analyzed plain audio.
    /// Trimming is disabled by default and is not applied to synchronized media.
    /// </summary>
    public SilenceTrimOptions SilenceTrim { get; init; }

    /// <summary>
    /// Loudness (LUFS) normalization: the target, the limiter ceiling and the cache folder. The default is
    /// -14 LUFS with peaks limited to -1 dBTP.
    /// </summary>
    public NormalizationOptions Normalization { get; init; }

    /// <summary>
    /// The scaled, smoothed CD+G picture; off by default (the classic picture).
    /// </summary>
    public CdgScalingOptions CdgScaling { get; init; }

    /// <summary>
    /// Video soundtracks whose codec FatzAudio decodes (MP3, MP2, AAC, AC-3, E-AC-3, FLAC, Opus, Vorbis) are decoded
    /// by FatzAudio from FFmpeg's packets instead of by FFmpeg (only the packets cross). Off by default: FFmpeg
    /// decodes every soundtrack. After a seek the packet that spans the target plays from its start (20-40 ms
    /// early); FFmpeg's path trims to the sample.
    /// </summary>
    public bool AudioEngineDecodesSoundtracks { get; init; }

    /// <summary>
    /// Whether a background video follows the media's transport (default <see langword="false"/>).
    /// <see langword="false"/>: the background loops on its own while it is shown, from the moment it
    /// appears, through the media's pause, stop, end and loop. <see langword="true"/>: it waits for
    /// Play, pauses with the media, shows its first frame again on Stop and at the end, and restarts
    /// when the media loops. Either way <see cref="PlayerCore.PauseBackground"/> pauses it
    /// explicitly until <see cref="PlayerCore.ResumeBackground"/>.
    /// </summary>
    public bool BackgroundFollowsMedia { get; init; }

    /// <summary>
    /// Bounded retry policy for network sources. <see langword="null"/> uses
    /// <see cref="NetworkRetryPolicy.Default"/> (one attempt, no retry).
    /// </summary>
    public NetworkRetryPolicy? NetworkRetry { get; init; }

    /// <summary>
    /// Certificate checks for <c>https</c> network video. <see langword="null"/> uses
    /// <see cref="NetworkTlsPolicy.Default"/> (certificates verified).
    /// </summary>
    public NetworkTlsPolicy? NetworkTls { get; init; }

    /// <summary>
    /// How far network video reads ahead of playback. <see langword="null"/> uses
    /// <see cref="NetworkReadAheadPolicy.Default"/> (20 s or 64 MB).
    /// </summary>
    public NetworkReadAheadPolicy? NetworkReadAhead { get; init; }

    /// <summary>
    /// How HDR video is shown on SDR output. The default tone maps HDR10 (PQ) and HLG video to SDR.
    /// </summary>
    public HdrToneMappingOptions HdrToneMapping { get; init; }

    /// <summary>
    /// What the player loads and accepts (Stage 043A). The default, <see cref="MediaPlayerMode.Full"/>,
    /// is the complete player; <see cref="MediaPlayerMode.Background"/> and
    /// <see cref="MediaPlayerMode.Audio"/> build only what they need.
    /// </summary>
    public MediaPlayerMode Mode { get; init; }

    /// <summary>
    /// The player's audio engine. <see langword="null"/>, the default, uses the built-in FatzAudio engine
    /// (<c>FatzAudioEngineFactory</c>) for files, CD+G, video audio and soundtracks. When the engine cannot start
    /// (for example the FatzAudio native library is missing), the player warns and starts without audio: video
    /// plays without sound and audio media does not open. To play on a deck of a mixer the application shares between
    /// players, set the deck (<c>FatzAudioMixerHost.Decks</c>).
    /// </summary>
    public IAudioEngineFactory? AudioEngineFactory { get; init; }

    /// <summary>
    /// Creates a default configuration with optimal settings for best quality.
    /// Uses automatic detection for video decoding.
    /// </summary>
    public MediaPlayerConfiguration()
    {
        VideoDecoding = VideoDecodingMethod.Auto;
        EnableLogging = false;
        EnablePerformanceLogging = false;
        EnableVerboseLogging = false;
        PresentationLeadRefreshIntervals = 0.75;
        AudioOutputFallbackMode = AudioOutputFallbackMode.FallbackToPrimary;
        SubtitleStyle = new SubtitleTextStyle();
        KaraokeStyle = new KaraokeTextStyle();
        ResetPitchOnMediaLoad = false;
        ResetTempoOnMediaLoad = false;
        SilenceTrim = default;
        Mode = MediaPlayerMode.Full;
    }

    /// <summary>
    /// Creates a configuration with a specific video decoding method.
    /// </summary>
    public MediaPlayerConfiguration(VideoDecodingMethod videoDecoding)
        : this()
    {
        VideoDecoding = videoDecoding;
    }

    /// <summary>
    /// Auto configuration - same as default constructor for compatibility.
    /// </summary>
    public static MediaPlayerConfiguration Auto => new();
}
