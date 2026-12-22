using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FatzMedia.Audio.Native;

namespace FatzMedia.Audio;

/// <summary>Where the headphone cue of a <see cref="DjMixer"/> goes.</summary>
public sealed class CueOutput
{
    CueOutput(int mode, int firstChannel, AudioDeviceInfo? headphones = null, bool lineUp = true)
    {
        Mode = mode;
        FirstChannel = firstChannel;
        Headphones = headphones;
        LineUp = lineUp;
    }

    internal int Mode { get; }

    /// <summary>The headphones of <see cref="Device"/>; null = the system default output (or not a second device).</summary>
    public AudioDeviceInfo? Headphones { get; }

    /// <summary>Whether <see cref="Device"/> lines the two outputs up (see <see cref="DjMixer.CueTrim"/>).</summary>
    public bool LineUp { get; }

    /// <summary>The first of the two cue channels, counted from 0 (<see cref="Channels"/> only).</summary>
    public int FirstChannel { get; }

    /// <summary>No headphone cue.</summary>
    public static CueOutput None { get; } = new(0, 0);

    /// <summary>
    /// Channels 3 and 4 of the master device (DJ controllers and many USB interfaces have 4 outputs): the same
    /// clock as the master, so no drift and no delay.
    /// </summary>
    public static CueOutput Channels34 { get; } = new(1, 2);

    /// <summary>
    /// One stereo output with a Y-cable: the master in mono on the left, the cue in mono on the right.
    /// </summary>
    public static CueOutput Split { get; } = new(3, 0);

    /// <summary>
    /// A second output device, such as USB headphones. It runs on its own clock: the cue reaches it through a small
    /// buffer kept steady by a resampler that moves by at most 0.05% (about 1 cent), whatever the drift or the rates.
    /// With <paramref name="lineUp"/> the faster output is delayed so the master in the headphones lands with the
    /// speakers (<see cref="DjMixer.Latency"/> says which one), except that the master is never delayed while a mic is
    /// monitored. A delay on the master is part of every heard position (<see cref="AudioStream.Clock"/>, CD+G and
    /// lyric surfaces). Not on iOS (use <see cref="Split"/>).
    /// </summary>
    /// <param name="headphones">The headphones (a playback device); null = the system default output.</param>
    /// <param name="lineUp">False delays neither output (the lowest latency on both).</param>
    /// <exception cref="ArgumentException"><paramref name="headphones"/> is not a playback device.</exception>
    public static CueOutput Device(AudioDeviceInfo? headphones = null, bool lineUp = true)
    {
        if (headphones is { Kind: not DeviceKind.Playback })
            throw new ArgumentException("Not a playback device.", nameof(headphones));
        return new CueOutput(2, 0, headphones, lineUp);
    }

    /// <summary>Two other channels of the master device, for a sound card with more outputs (channels 5-6 of a 5.1 card: 4).</summary>
    /// <param name="firstChannel">The first of the two cue channels, counted from 0 (2 or more).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="firstChannel"/> is below 2.</exception>
    public static CueOutput Channels(int firstChannel)
    {
        if (firstChannel < 2 || firstChannel > 30) throw new ArgumentOutOfRangeException(nameof(firstChannel));
        return new CueOutput(1, firstChannel);
    }
}

/// <summary>How small the mixer's output period is.</summary>
public enum LatencyMode
{
    /// <summary>The engine's period (<see cref="AudioEngineOptions"/>).</summary>
    Normal = 0,
    /// <summary>
    /// The smallest shared-mode period the system gives: WASAPI's low-latency mode on Windows (at the device's own
    /// sample rate; it needs a driver that offers small periods), about 5 ms elsewhere.
    /// </summary>
    Low = 1,
    /// <summary>
    /// Windows WASAPI exclusive, for live mic monitoring: 3 ms periods for the output and the mic inputs. Other apps
    /// can't use those devices meanwhile, and the Windows volume no longer applies (the mixer's gains and
    /// <see cref="OutputDevice.Volume"/> still do). <see cref="ErrorCode.NotImplemented"/> on other systems;
    /// <see cref="ErrorCode.Device"/> when another app holds the device.
    /// </summary>
    Exclusive = 2,
}

/// <summary>How the crossfader shares the level between its two sides.</summary>
public enum CrossfaderCurve
{
    /// <summary>Steady loudness over the travel: each side at -3 dB in the middle (the default).</summary>
    ConstantPower = 0,
    /// <summary>Each side at -6 dB in the middle: a slight dip.</summary>
    Linear = 1,
}

/// <summary>Which side of the crossfader a deck is on.</summary>
public enum CrossfaderSide
{
    /// <summary>Not on the crossfader: always at full level.</summary>
    Thru = 0,
    /// <summary>Side A (crossfader at 0).</summary>
    A = 1,
    /// <summary>Side B (crossfader at 1).</summary>
    B = 2,
}

/// <summary>Mixer parameters that can be ramped with <see cref="DjMixer.Ramp"/>.</summary>
public enum MixerParameter
{
    /// <summary>The crossfader: 0 = side A only, 0.5 = the middle, 1 = side B only.</summary>
    Crossfader = 0,
    /// <summary>Linear master gain before the limiter, 0..4.</summary>
    MasterGain = 1,
    /// <summary>The headphones' blend: 0 = cue only, 1 = master only.</summary>
    CueMix = 2,
    /// <summary>Linear headphone gain, 0..4.</summary>
    CueGain = 3,
}

/// <summary>Deck parameters that can be ramped with <see cref="DjDeck.Ramp"/>.</summary>
public enum DeckParameter
{
    /// <summary>The channel fader, linear 0..1.</summary>
    Gain = 0,
    /// <summary>The trim in dB, -12..12.</summary>
    TrimDb = 1,
    /// <summary>The low band in dB, <see cref="DeckEq.Kill"/>..6.</summary>
    EqLowDb = 2,
    /// <summary>The mid band in dB, <see cref="DeckEq.Kill"/>..6.</summary>
    EqMidDb = 3,
    /// <summary>The high band in dB, <see cref="DeckEq.Kill"/>..6.</summary>
    EqHighDb = 4,
}

/// <summary>Options for <see cref="AudioEngine.CreateDjMixer"/>.</summary>
public sealed class DjMixerOptions
{
    /// <summary>Number of decks: 2 (more are planned).</summary>
    public int Decks { get; init; } = 2;

    /// <summary>The master output; null = the system default device (followed when it changes).</summary>
    public AudioDeviceInfo? Output { get; init; }

    /// <summary>Where the headphone cue goes; defaults to <see cref="CueOutput.None"/>.</summary>
    public CueOutput Cue { get; init; } = CueOutput.None;

    /// <summary>The output period; defaults to <see cref="LatencyMode.Low"/>.</summary>
    public LatencyMode Latency { get; init; } = LatencyMode.Low;

    /// <summary>
    /// The sound stays where it was put: the master plays on <see cref="Output"/> and the headphones of
    /// <see cref="CueOutput.Device"/> on theirs, and neither ever falls back to the system default or to the other's
    /// device. False by default. Both must be devices with an id (not the default), and not the same one.
    /// </summary>
    /// <remarks>
    /// An output that goes away, or that the system moves, goes silent at once and is closed: the master raises
    /// <see cref="DjMixer.OutputLost"/> (and <see cref="AudioStream.DeviceChanged"/> with <see cref="StreamEventArgs.Value"/> 2
    /// on the decks' streams, which stay loaded and no longer advance), the headphones raise <see cref="DjMixer.CueLost"/>
    /// while the master plays on. Neither comes back by itself, not even when the device returns: call
    /// <see cref="DjMixer.SetOutputDevice"/> or <see cref="DjMixer.SetCueDevice"/>. A cue on channels of the master device
    /// or on its right side goes silent with the master. <see cref="DjMixer.CueMix"/> still puts as much of the master in
    /// the headphones as you ask for.
    /// </remarks>
    public bool NoFallback { get; init; }

    /// <summary>
    /// With <see cref="NoFallback"/> and <see cref="CueOutput.Device"/>: headphones that can't be had when the mixer is
    /// made (none named, unknown, the master's own device, or they won't open) don't fail it. The room plays and the cue is
    /// silent, without a <see cref="DjMixer.CueLost"/>, until <see cref="DjMixer.SetCueDevice"/> opens headphones. False by
    /// default.
    /// </summary>
    public bool CueOptional { get; init; }
}

/// <summary>What a <see cref="DjMixer"/>'s outputs and inputs add up to. Times the system does not report are estimated from the device's buffer sizes.</summary>
/// <param name="Master">The master output: the system's buffer plus the limiter's look-ahead (about 2 ms).</param>
/// <param name="Cue">The headphones: the output's buffer (the cue is not limited, so it has no look-ahead); on a
/// second device also the bridge and any alignment delay.</param>
/// <param name="CueAlignment">The delay added to line up a second-device cue (on the output <paramref name="CueAligned"/> names).</param>
/// <param name="MicInput">Per mic slot: the input buffer plus the drift-corrected bridge; null = no mic in the slot.</param>
/// <param name="MicMonitor">Per mic slot: mic to speaker, the input plus the master (with any delay on it); null = no mic in the slot.</param>
/// <param name="CueAligned">Which output <paramref name="CueAlignment"/> delays, or why neither is.</param>
public sealed record MixerLatency(TimeSpan Master, TimeSpan Cue, TimeSpan CueAlignment,
    IReadOnlyList<TimeSpan?> MicInput, IReadOnlyList<TimeSpan?> MicMonitor, CueAlign CueAligned = CueAlign.None);

/// <summary>How a second-device cue (<see cref="CueOutput.Device"/>) is lined up with the master.</summary>
public enum CueAlign
{
    /// <summary>Nothing delayed: no second device (or not open yet), or the outputs already line up (within 1 ms).</summary>
    None = 0,
    /// <summary>The headphones are delayed by <see cref="MixerLatency.CueAlignment"/>.</summary>
    Cue = 1,
    /// <summary>The master is delayed by <see cref="MixerLatency.CueAlignment"/> (part of <see cref="MixerLatency.Master"/> and every heard position).</summary>
    Master = 2,
    /// <summary>The master is the faster output but a mic is monitored, so it is not delayed: the headphones are <see cref="MixerLatency.Cue"/> - <see cref="MixerLatency.Master"/> late.</summary>
    Skipped = 3,
    /// <summary>Lining up is off (<see cref="CueOutput.Device"/> with lineUp false).</summary>
    Off = 4,
}

/// <summary>A deck loop between two source frames.</summary>
/// <param name="In">The loop's first frame.</param>
/// <param name="Out">The frame it turns back at.</param>
public readonly record struct DeckLoop(long In, long Out);

/// <summary>A deck loop between two source times (<see cref="DjDeck.LoopTime"/>).</summary>
/// <param name="In">Where the loop starts.</param>
/// <param name="Out">Where it turns back.</param>
public readonly record struct DeckLoopTime(TimeSpan In, TimeSpan Out);

/// <summary>
/// A DJ mixer: decks on one output device, each with a channel fader, a trim, an isolator EQ with kills and a meter,
/// a crossfader between them, a master gain and a limiter that is always on, plus a headphone cue.
/// </summary>
/// <remarks>
/// Decks hold ordinary <see cref="AudioStream"/>s: play, pause, seek, tempo, pitch, markers, CD+G and lyrics work on
/// them as on any stream, and every deck shares the master device's clock (<see cref="Output"/>), so
/// <see cref="AudioStream.PlayAt"/> on two decks starts them on the same frame. Disposing the mixer unloads its decks
/// (their streams stay open) and closes the device.
/// </remarks>
/// <example>
/// <code>
/// using var mixer = engine.CreateDjMixer(new DjMixerOptions { Cue = CueOutput.Channels34 });
/// DjDeck a = mixer.Decks[0], b = mixer.Decks[1];
/// a.Load(engine.OpenFile(@"C:\karaoke\song1.mp3"));
/// a.Stream!.Play();
/// a.Eq.Low = -6;
/// a.Eq.High = DeckEq.Kill;
/// b.Cue = true;                                        // in the headphones
/// mixer.Crossfader.Ramp(1f, TimeSpan.FromSeconds(8));  // to side B over 8 s
/// Span&lt;float&gt; peak = stackalloc float[2], rms = stackalloc float[2];
/// a.GetLevels(peak, rms);                              // the channel meter, each frame without allocating
/// </code>
/// </example>
public sealed partial class DjMixer : IDisposable
{
    readonly DjDeck[] _decks;
    readonly List<Mic> _mics = [];
    readonly EventState _events;

    internal unsafe DjMixer(AudioEngine engine, nint mixer, OutputDevice output)
    {
        Engine = engine;
        Native = mixer;
        Output = output;
        _decks = new DjDeck[2];
        for (var i = 0; i < _decks.Length; i++)
        {
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_get_deck(mixer, (uint)i, out var d));
            _decks[i] = new DjDeck(this, i, d);
        }
        Crossfader = new DjCrossfader(this);
        AutoMix = new DjAutoMix(this);
        // The state lives until the device closes (fa_mixer_destroy waits for running callbacks).
        _events = new EventState(this);
        var gc = output.Handle.Pin(_events);
        var rc = NativeMethods.fa_mixer_set_event_callback(mixer, &OnNativeEvent, (void*)GCHandle.ToIntPtr(gc));
        if (rc < 0)
        {
            output.Handle.Unpin(gc);
            throw new AudioException((ErrorCode)rc);
        }
    }

    /// <summary>The engine the mixer belongs to.</summary>
    public AudioEngine Engine { get; }

    /// <summary>
    /// The master output as an ordinary device: its clock (<see cref="OutputDevice.Time"/>), levels, spectrum and
    /// recording. The mixer owns it: disposing it disposes the mixer.
    /// </summary>
    public OutputDevice Output { get; }

    /// <summary>The decks, in order (deck 1 starts on crossfader side A, deck 2 on side B).</summary>
    public IReadOnlyList<DjDeck> Decks => _decks;

    /// <summary>The crossfader.</summary>
    public DjCrossfader Crossfader { get; }

    /// <summary>Linear master gain before the limiter, 0..4 (1 = unity); changes glide over 5 ms.</summary>
    public float MasterGain { get => Get(MixerParameter.MasterGain); set => Set(MixerParameter.MasterGain, value); }

    /// <summary>The headphones' blend: 0 = the cue only (default), 1 = the master only.</summary>
    public float CueMix { get => Get(MixerParameter.CueMix); set => Set(MixerParameter.CueMix, value); }

    /// <summary>Linear headphone gain, 0..4 (1 = unity).</summary>
    public float CueGain { get => Get(MixerParameter.CueGain); set => Set(MixerParameter.CueGain, value); }

    /// <summary>
    /// Second-device cue: a correction to the master's reported latency when the outputs are lined up, -250..250 ms.
    /// Raise it when the headphones sound early against the speakers, lower it when they sound late. Takes effect at
    /// once (a short gap in the output it delays).
    /// </summary>
    public TimeSpan CueTrim
    {
        get => TimeSpan.FromMilliseconds(Get(ParamCueTrimMs));
        set => Set(ParamCueTrimMs, (float)value.TotalMilliseconds);
    }

    const MixerParameter ParamCueTrimMs = (MixerParameter)4;   // FA_MIX_CUE_TRIM_MS: not rampable, so not public

    /// <summary>
    /// Second-device cue: opens other headphones, or the same again after <see cref="CueLost"/>; they are lined up anew.
    /// </summary>
    /// <remarks>
    /// Opening headphones can take seconds (Bluetooth). Only this call waits for it, and <see cref="CloseCueDevice"/> and
    /// <see cref="LatencyMode"/>; no other call on the mixer and its decks does. The headphones that are open play on until the
    /// others are, and stay when those won't open. The same ones again are closed first.
    /// </remarks>
    /// <param name="headphones">A playback device; null = the system default output (not with <see cref="DjMixerOptions.NoFallback"/>).</param>
    /// <exception cref="ArgumentException"><paramref name="headphones"/> is not a playback device.</exception>
    /// <exception cref="AudioException"><see cref="ErrorCode.InvalidArgument"/> when the mixer was made without
    /// <see cref="CueOutput.Device"/>, or with <see cref="DjMixerOptions.NoFallback"/> for the default or the master's
    /// device (the headphones stay as they are; <see cref="CloseCueDevice"/> is how to have none); the open error when the device won't open (<see cref="IsCueOpen"/> says whether the ones before still play).</exception>
    public unsafe void SetCueDevice(AudioDeviceInfo? headphones)
    {
        if (headphones is { Kind: not DeviceKind.Playback })
            throw new ArgumentException("Not a playback device.", nameof(headphones));
        using var lease = Lease();
        var id = headphones?.Id is { } devId ? (byte*)Marshal.StringToCoTaskMemUTF8(devId) : null;
        try
        {
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_set_cue_device(Native, id));
        }
        finally
        {
            if (id != null) Marshal.FreeCoTaskMem((nint)id);
        }
    }

    /// <summary>
    /// Second-device cue: closes the headphones and forgets their device, which the master may then move to. The cue is
    /// silent, without a <see cref="CueLost"/>, and the master plays on untouched, until <see cref="SetCueDevice"/> opens
    /// headphones again. Does nothing when none are open.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    /// <exception cref="AudioException"><see cref="ErrorCode.InvalidArgument"/> when the mixer was made without
    /// <see cref="CueOutput.Device"/>.</exception>
    public void CloseCueDevice()
    {
        using var lease = Lease();
        AudioException.ThrowIfFailed(NativeMethods.fa_mixer_close_cue_device(Native));
    }

    /// <summary>
    /// Second-device cue: whether headphones are open. False also after a loss, before <see cref="CueLost"/> is raised for it, and
    /// for a mixer made without them.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    public bool IsCueOpen
    {
        get
        {
            using var lease = Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_is_cue_open(Native, out var open));
            return open != 0;
        }
    }

    /// <summary>
    /// The headphones' meter: peak and RMS of what the cue sends them, after <see cref="CueMix"/> and
    /// <see cref="CueGain"/> (in stereo, also with <see cref="CueOutput.Split"/>). A deck's own meter is after its fader, so
    /// this one shows a deck that is in the headphones only. Silence without headphones: none asked for, not open, closed or
    /// gone. The first call starts measuring, so it reads silence.
    /// </summary>
    /// <param name="window">Length of the measurement window; defaults to 50 ms, at most about 1 s.</param>
    /// <returns>Levels for left and right.</returns>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    public StreamLevels GetCueLevels(TimeSpan? window = null)
    {
        var peak = new float[2];
        var rms = new float[2];
        GetCueLevels(peak, rms, window);
        return new StreamLevels(peak, rms);
    }

    /// <summary>Like <see cref="GetCueLevels(TimeSpan?)"/>, into your own buffers (no allocation per call).</summary>
    /// <param name="peak">Receives the left and right peaks (at least 2 values).</param>
    /// <param name="rms">Receives the left and right RMS values (at least 2 values).</param>
    /// <param name="window">Length of the measurement window; defaults to 50 ms, at most about 1 s.</param>
    /// <exception cref="ArgumentException">A span shorter than 2.</exception>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    public unsafe void GetCueLevels(Span<float> peak, Span<float> rms, TimeSpan? window = null)
    {
        if (peak.Length < 2 || rms.Length < 2) throw new ArgumentException("Room for left and right is needed.", peak.Length < 2 ? nameof(peak) : nameof(rms));
        using var lease = Lease();
        fixed (float* pp = peak)
        fixed (float* pr = rms)
        {
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_get_cue_levels(
                Native, TimeConvert.ToNanoseconds(window ?? StreamLevels.DefaultWindow), pp, pr, 2));
        }
    }

    /// <summary>
    /// Moves the master output to another device and starts it: the decks play on from where they are, after a gap of
    /// about one device start. The way back after <see cref="OutputLost"/>. With a cue on other channels
    /// (<see cref="CueOutput.Channels34"/>), a device without them plays the master only
    /// (<see cref="CueChannel"/> is null).
    /// </summary>
    /// <param name="device">A playback device; null = the system default, which it then follows (not with
    /// <see cref="DjMixerOptions.NoFallback"/>).</param>
    /// <exception cref="ArgumentException"><paramref name="device"/> is not a playback device.</exception>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    /// <exception cref="AudioException"><see cref="ErrorCode.InvalidArgument"/> with <see cref="DjMixerOptions.NoFallback"/>
    /// for the default or the headphones' device, <see cref="ErrorCode.NotFound"/> for an unknown one (nothing changes);
    /// <see cref="ErrorCode.Device"/> when it can't be opened (the output stays where it was, or silent when that is
    /// gone), or when it opens but won't start (it is then on the new device, silent; call again);
    /// <see cref="ErrorCode.Busy"/> while a latency check runs.</exception>
    /// <example>
    /// <code>
    /// mixer.OutputLost += (_, _) => ShowOutputLost();        // the room is silent, not in the headphones
    /// // The DJ plugged the interface in again and pressed "Reconnect":
    /// if (engine.OutputDevices.FirstOrDefault(d => d.Id == speakersId) is { } speakers)
    ///     mixer.SetOutputDevice(speakers);
    /// </code>
    /// </example>
    public void SetOutputDevice(AudioDeviceInfo? device)
    {
        if (device is { Kind: not DeviceKind.Playback })
            throw new ArgumentException("Not a playback device.", nameof(device));
        using var lease = Lease();
        AudioException.ThrowIfFailed(NativeMethods.fa_mixer_set_device(Native, device?.Id));
        Output.Info = device;
    }

    /// <summary>The output device's channel count now (it can change when the default device changes).</summary>
    public int OutputChannels
    {
        get
        {
            using var lease = Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_get_output_channels(Native, out var ch, out _));
            return (int)ch;
        }
    }

    /// <summary>
    /// The first output channel carrying the cue (counted from 0), or null when the cue has no channels now: no cue,
    /// or a device that does not have them (the system default changed to a stereo device).
    /// </summary>
    public int? CueChannel
    {
        get
        {
            using var lease = Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_get_output_channels(Native, out _, out var cue));
            return cue < 0 ? null : cue;
        }
    }

    /// <summary>The mics, in the order added (at most 2).</summary>
    public IReadOnlyList<Mic> Mics
    {
        get
        {
            lock (_mics) return field;
        }

        private set;
    } = [];

    /// <summary>
    /// Adds a karaoke mic. It fades in once its input runs. Two mics can share a 2-input interface (channels 0 and 1).
    /// The app asks for the microphone permission first (Android manifest and prompt, macOS and iOS usage strings).
    /// </summary>
    /// <param name="options">The input and channel; null = the default input, all channels summed.</param>
    /// <exception cref="ArgumentException"><see cref="MicOptions.Device"/> is not an input device.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="MicOptions.Channel"/> is negative.</exception>
    /// <exception cref="AudioException"><see cref="ErrorCode.Busy"/> for a third mic;
    /// <see cref="ErrorCode.NotEnoughChannels"/> when the device has no such channel;
    /// <see cref="ErrorCode.PermissionDenied"/> without the microphone permission.</exception>
    public unsafe Mic AddMic(MicOptions? options = null)
    {
        options ??= new MicOptions();
        if (options.Device is { Kind: not DeviceKind.Capture })
            throw new ArgumentException("Not an input device.", nameof(options));
        if (options.Channel < 0) throw new ArgumentOutOfRangeException(nameof(options), "Channel must be 0 or more.");
        FaMicConfig c;
        NativeMethods.fa_mic_config_init(&c);
        c.Channel = options.Channel ?? -1;
        c.Monitor = options.Monitor ? 1 : 0;
        c.Flags = (options.DucksMusic ? 1u : 0u) | (options.KeepOsProcessing ? 2u : 0u);
        var id = options.Device?.Id is { } devId ? (byte*)Marshal.StringToCoTaskMemUTF8(devId) : null;
        var handle = new MicHandle();
        using var lease = Lease();
        nint native;
        try
        {
            c.DeviceId = id;
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_add_mic(Native, &c, out native));
        }
        finally
        {
            if (id != null) Marshal.FreeCoTaskMem((nint)id);
        }
        handle.Initialize(native, Output.Handle);
        Mic mic;
        try
        {
            mic = new Mic(this, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        lock (_mics)
        {
            _mics.Add(mic);
            Mics = Array.AsReadOnly(_mics.ToArray());
        }
        return mic;
    }

    internal void Forget(Mic mic)
    {
        lock (_mics)
        {
            if (_mics.Remove(mic)) Mics = Array.AsReadOnly(_mics.ToArray());
        }
    }

    /// <summary>
    /// The latency mode the output and the mic inputs run in. Setting it closes and opens the devices again (a moment
    /// of silence); playback carries on where it was. A mic input that won't open in the new mode raises
    /// <see cref="InputLost"/>.
    /// </summary>
    /// <exception cref="AudioException">The mode can't be had (<see cref="LatencyMode.Exclusive"/>): the mixer
    /// stays in its mode; <see cref="ErrorCode.Busy"/> while <see cref="MeasureLatencyAsync"/> runs.</exception>
    public LatencyMode LatencyMode
    {
        get
        {
            using var lease = Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_get_latency_mode(Native, out var mode));
            return (LatencyMode)mode;
        }
        set
        {
            using var lease = Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_set_latency_mode(Native, (int)value));
        }
    }

    /// <summary>
    /// The setup check, for the app's setup screen: plays short test sounds through the speakers, listens on
    /// <paramref name="mic"/>, and says how long the mic takes to reach the speakers, how much mic gain the room takes
    /// before it feeds back, and whether to monitor the mics. Put the mic where the singer will stand. It takes 3-6 s
    /// per mode measured, with the music and the mics silenced while the test sounds play. Afterwards the mixer uses
    /// the measured time for that mic and mode (<see cref="Mic.MonitorLatency"/>, the vocals' recording alignment).
    /// Keep the mic until the task completes.
    /// </summary>
    /// <param name="mic">The mic to measure, which must belong to this mixer.</param>
    /// <param name="options">Which modes to measure and how; <see langword="null"/> measures the mixer's own mode.</param>
    /// <param name="cancellationToken">Cancels a check that has not begun. Once the test sounds play it runs to its end
    /// (the mixer must go back to its own mode), and so the token is then ignored.</param>
    /// <exception cref="OperationCanceledException">The token was cancelled before the check began.</exception>
    /// <exception cref="ArgumentException"><paramref name="mic"/> is another mixer's.</exception>
    /// <exception cref="AudioException"><see cref="ErrorCode.Busy"/> while another check runs;
    /// <see cref="ErrorCode.Device"/> when only the mixer's own mode is measured and its output isn't running, or when
    /// the mixer can't go back to its own mode after <see cref="LatencyCheckOptions.AllModes"/> (it stays in the last
    /// mode measured).</exception>
    /// <example>
    /// <code>
    /// var check = await mixer.MeasureLatencyAsync(mic, new LatencyCheckOptions { AllModes = true });
    /// if (check.Advice == CheckAdvice.Monitor)
    /// {
    ///     mixer.LatencyMode = check.AdvisedMode;
    ///     mic.Monitor = true;
    /// }
    /// </code>
    /// </example>
    public Task<LatencyCheck> MeasureLatencyAsync(Mic mic, LatencyCheckOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mic);
        if (mic.Mixer != this) throw new ArgumentException("The mic is another mixer's.", nameof(mic));
        options ??= new LatencyCheckOptions();
        // A check that has begun cannot be stopped half way (the mixer must go back to its own mode), so the token only counts before it begins.
        return Task.Run(() => MeasureLatency(mic, options), cancellationToken);
    }

    unsafe LatencyCheck MeasureLatency(Mic mic, LatencyCheckOptions options)
    {
        FaLatencyCheckConfig c;
        FaLatencyCheck r = default;
        NativeMethods.fa_latency_check_config_init(&c);
        c.Flags = options.AllModes ? 1u : 0u;
        c.MaxLevelDb = options.MaxLevelDb;
        c.MaxMonitor = TimeConvert.ToNanoseconds(options.MaxMonitor);
        r.StructSize = (uint)sizeof(FaLatencyCheck);
        using (Lease()) AudioException.ThrowIfFailed(NativeMethods.fa_mixer_measure_latency(Native, mic.Handle, &c, &r));
        var modes = new LatencyCheckMode[Math.Min(r.Count, 3)];
        for (var i = 0; i < modes.Length; i++)
        {
            var m = i == 0 ? r.Mode0 : i == 1 ? r.Mode1 : r.Mode2;
            modes[i] = new LatencyCheckMode((LatencyMode)m.Mode, m.Result == 0 ? null : (ErrorCode)m.Result,
                TimeConvert.FromNanoseconds(m.MicToSpeaker), TimeConvert.FromNanoseconds(m.Spread),
                TimeConvert.FromNanoseconds(m.Reported), m.MaxGainDb, m.LevelDb);
        }
        return new LatencyCheck(modes, (CheckAdvice)r.Advice, (LatencyMode)r.AdvisedMode);
    }

    /// <summary>The native latency struct, with no allocations (for <see cref="Mic.InputLatency"/> polled by meters).</summary>
    internal unsafe FaMixerLatency ReadLatency()
    {
        FaMixerLatency l = default;
        l.StructSize = (uint)sizeof(FaMixerLatency);
        using (Lease()) AudioException.ThrowIfFailed(NativeMethods.fa_mixer_get_latency(Native, &l));
        return l;
    }

    /// <summary>A mic latency from the native struct: negative means no mic in that slot.</summary>
    internal static TimeSpan? MicNs(long ns) => ns < 0 ? null : TimeConvert.FromNanoseconds(ns);

    /// <summary>What the mixer's outputs and mic inputs add up to now.</summary>
    public unsafe MixerLatency Latency
    {
        get
        {
            var l = ReadLatency();
            var input = new TimeSpan?[2];
            var monitor = new TimeSpan?[2];
            for (var i = 0; i < 2; i++)
            {
                input[i] = MicNs(l.MicInput[i]);
                monitor[i] = MicNs(l.MicMonitor[i]);
            }
            return new MixerLatency(TimeConvert.FromNanoseconds(l.Master), TimeConvert.FromNanoseconds(l.Cue),
                TimeConvert.FromNanoseconds(l.CueAlignment), input, monitor, (CueAlign)l.CueAlign);
        }
    }

    /// <summary>The mics' shared reverb and echo; set a new record to change them.</summary>
    public unsafe MicEffects MicEffects
    {
        get
        {
            FaMicEffects e;
            NativeMethods.fa_mic_effects_init(&e);
            using (Lease()) AudioException.ThrowIfFailed(NativeMethods.fa_mixer_get_mic_effects(Native, &e));
            return new MicEffects
            {
                ReverbSize = e.ReverbSize,
                ReverbDamping = e.ReverbDamping,
                EchoTime = TimeSpan.FromMilliseconds(e.EchoTimeMs),
                EchoFeedback = e.EchoFeedback,
                EchoTone = e.EchoTone,
            };
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            FaMicEffects e;
            NativeMethods.fa_mic_effects_init(&e);
            e.ReverbSize = value.ReverbSize;
            e.ReverbDamping = value.ReverbDamping;
            e.EchoTimeMs = (float)value.EchoTime.TotalMilliseconds;
            e.EchoFeedback = value.EchoFeedback;
            e.EchoTone = value.EchoTone;
            using (Lease()) AudioException.ThrowIfFailed(NativeMethods.fa_mixer_set_mic_effects(Native, &e));
        }
    }

    /// <summary>
    /// How a host mic (<see cref="MicOptions.DucksMusic"/>) ducks the music; on with the <see cref="FatzMedia.Audio.Ducking"/>
    /// defaults from the start. Null turns it off (and reads back as null when off). Singers never duck the music.
    /// </summary>
    public unsafe Ducking? Ducking
    {
        get
        {
            FaDucking d;
            NativeMethods.fa_ducking_init(&d);
            using (Lease()) AudioException.ThrowIfFailed(NativeMethods.fa_mixer_get_ducking(Native, &d));
            if (d.DepthDb == 0f) return null;
            return new Ducking
            {
                DepthDb = d.DepthDb,
                Attack = TimeConvert.FromNanoseconds(d.Attack),
                Hold = TimeConvert.FromNanoseconds(d.Hold),
                Release = TimeConvert.FromNanoseconds(d.Release),
                ThresholdDb = d.ThresholdDb,
            };
        }
        set
        {
            using var lease = Lease();
            if (value is null)
            {
                AudioException.ThrowIfFailed(NativeMethods.fa_mixer_set_ducking(Native, null));
                return;
            }
            FaDucking d;
            NativeMethods.fa_ducking_init(&d);
            d.DepthDb = value.DepthDb;
            d.Attack = TimeConvert.ToNanoseconds(value.Attack);
            d.Hold = TimeConvert.ToNanoseconds(value.Hold);
            d.Release = TimeConvert.ToNanoseconds(value.Release);
            d.ThresholdDb = value.ThresholdDb;
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_set_ducking(Native, &d));
        }
    }

    /// <summary>
    /// Starts encoders attached to this mixer's taps (<see cref="AudioEncoder.Record(DjMixer, MixerTap)"/>) together,
    /// on one device frame, so the files line up in any editor. The vocals start later by the mics' input latency and
    /// the master's output latency, so the voice lines up with the music as the singer heard it.
    /// </summary>
    /// <param name="encoders">Encoders attached to this mixer and not started yet.</param>
    /// <param name="startAt">When to start on the <see cref="OutputDevice.Time"/> clock of <see cref="Output"/>; null, or a time less than one mixer block (2048 frames) ahead, starts one block ahead.</param>
    /// <param name="rawTiming">Start the vocals on the same frame instead (the voice as it reached the mixer).</param>
    /// <exception cref="AudioException"><see cref="ErrorCode.InvalidArgument"/> for an encoder not on this mixer;
    /// <see cref="ErrorCode.Busy"/> for one already started.</exception>
    /// <example>
    /// <code>
    /// using var master = AudioEncoder.Create("night.flac", new EncoderOptions { Format = EncodeFormat.Flac });
    /// using var vocals = AudioEncoder.Create("vocals.wav");
    /// master.Record(mixer, MixerTap.Master);
    /// vocals.Record(mixer, MixerTap.Vocals);
    /// mixer.StartRecording([master, vocals]);
    /// </code>
    /// </example>
    public unsafe void StartRecording(IReadOnlyList<AudioEncoder> encoders, TimeSpan? startAt = null, bool rawTiming = false)
    {
        ArgumentNullException.ThrowIfNull(encoders);
        if (startAt < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(startAt));
        var handles = new EncoderHandle[encoders.Count];
        var native = new nint[encoders.Count];
        var added = 0;
        try
        {
            for (; added < handles.Length; added++)
            {
                var h = (encoders[added] ?? throw new ArgumentNullException(nameof(encoders))).Handle;
                var ok = false;
                h.DangerousAddRef(ref ok);
                handles[added] = h;
                native[added] = h.DangerousGetHandle();
            }
            using var lease = Lease();
            fixed (nint* p = native)
            {
                AudioException.ThrowIfFailed(NativeMethods.fa_mixer_start_recording(Native, p, (uint)native.Length,
                    startAt is { } t ? TimeConvert.ToNanoseconds(t) : 0, rawTiming ? 1u : 0u));
            }
        }
        finally
        {
            for (var i = 0; i < added; i++) handles[i].DangerousRelease();
        }
    }

    /// <summary>
    /// A mic's input device went away (unplugged, or taken by another app). The mic goes silent and the mix carries
    /// on; dispose it and add a new one when the device is back. Raised on the engine's event thread.
    /// </summary>
    public event EventHandler<MicEventArgs>? InputLost;

    /// <summary>
    /// The headphones of a second-device cue went away. The cue goes silent and the master plays on untouched (keeping
    /// any delay); <see cref="SetCueDevice"/> opens headphones again. Raised on the engine's event thread.
    /// </summary>
    public event EventHandler? CueLost;

    /// <summary>
    /// The master output of a mixer made with <see cref="DjMixerOptions.NoFallback"/> went away: it is silent, closed and
    /// stopped, and nothing plays elsewhere. <see cref="SetOutputDevice"/> opens it again. Raised once per loss, on the
    /// engine's event thread. A mixer without that option never raises it: its output is reopened on the system default.
    /// </summary>
    public event EventHandler? OutputLost;

    sealed class EventState : IDeviceState
    {
        readonly Dictionary<long, TaskCompletionSource<bool>> _ramps = [];
        long _lastTag;
        bool _closed;

        public EventState(DjMixer m) => Mixer = new WeakReference<DjMixer>(m);
        public WeakReference<DjMixer> Mixer { get; }

        /// <summary>A tag for a ramp whose end is awaited, and the task of its end.</summary>
        public (long Tag, Task<bool> Task) AddRamp()
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_ramps)
            {
                ObjectDisposedException.ThrowIf(_closed, typeof(DjMixer));
                _ramps[++_lastTag] = tcs;
                return (_lastTag, tcs.Task);
            }
        }

        public void RemoveRamp(long tag)
        {
            lock (_ramps) _ramps.Remove(tag);
        }

        public void EndRamp(long tag, bool reached)
        {
            TaskCompletionSource<bool>? tcs;
            lock (_ramps)
            {
                if (!_ramps.Remove(tag, out tcs)) return;
            }
            tcs.TrySetResult(reached);
        }

        public void DeviceClosed()
        {
            List<TaskCompletionSource<bool>> pending;
            lock (_ramps)
            {
                _closed = true;
                pending = [.. _ramps.Values];
                _ramps.Clear();
            }
            foreach (var tcs in pending) tcs.TrySetCanceled();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe void OnNativeEvent(FaMixerEvent* ev, void* user)
    {
        try
        {
            if (ev == null || user == null) return;
            if (NativeUser.From<EventState>(user) is not { } st) return;
            if (ev->Type == NativeConstants.EventRampDone) st.EndRamp(ev->Value, ev->Reached != 0);
            else if (st.Mixer.TryGetTarget(out var mixer))
                mixer.Raise(ev->Type, ev->Index, ev->Mic);
        }
        catch (Exception ex)
        {
            // never throw across the native boundary
            AudioEngine.ReportCallbackException(null, ex);
        }
    }

    internal void Raise(int type, uint index, nint native)
    {
        const int DeviceChangedType = 7, InputLostType = 16, CueLostType = 17;
        if (AutoMix.Raise(type, index)) return;
        if (type is CueLostType or DeviceChangedType)
        {
            try
            {
                (type == CueLostType ? CueLost : OutputLost)?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                // a handler's exception must not stop the event thread
                AudioEngine.ReportCallbackException(this, ex);
            }
            return;
        }
        if (type != InputLostType) return;
        Mic? mic;
        lock (_mics) mic = _mics.Find(m => m.NativeHandle == native);
        if (mic is null) return;
        try
        {
            InputLost?.Invoke(this, new MicEventArgs(mic));
        }
        catch (Exception ex)
        {
            // a handler's exception must not stop the event thread
            AudioEngine.ReportCallbackException(this, ex);
        }
    }

    /// <summary>Ramps a mixer parameter to a target and returns at once.</summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="target">The target value (clamped to the parameter's range).</param>
    /// <param name="duration">The ramp's length.</param>
    /// <param name="curve">The ramp's shape; defaults to <see cref="Curve.Linear"/>.</param>
    /// <param name="startAt">When to start on the <see cref="OutputDevice.Time"/> clock of <see cref="Output"/>; null starts now.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> or <paramref name="startAt"/> is negative.</exception>
    public unsafe void Ramp(MixerParameter parameter, float target, TimeSpan duration, Curve? curve = null, TimeSpan? startAt = null)
    {
        var (durationNs, startNs, c) = TimeConvert.RampArgs(duration, startAt, curve);
        var ramp = c.ToNative();
        using (Lease())
        {
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_ramp_param(Native, (int)parameter, target,
                durationNs, startNs, &ramp));
        }
        GC.KeepAlive(c);
    }

    /// <summary>
    /// Starts a ramp and completes when it is over. It runs in the mixer on the device clock, exact to the sample and
    /// whatever is on the decks, and starts from the value the parameter has now, also in the middle of another ramp.
    /// It stands still only while the output is stopped or lost.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="target">The target value (clamped to the parameter's range).</param>
    /// <param name="duration">The ramp's length.</param>
    /// <param name="curve">The ramp's shape; defaults to <see cref="Curve.Linear"/>.</param>
    /// <param name="startAt">When to start on the <see cref="OutputDevice.Time"/> clock of <see cref="Output"/>; null starts now.</param>
    /// <param name="cancellationToken">Cancels the wait (the ramp continues).</param>
    /// <returns>True when the parameter reached <paramref name="target"/>; false when a set, another ramp or auto-mix
    /// took over before. Canceled when the mixer is disposed first.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> or <paramref name="startAt"/> is negative.</exception>
    /// <example>
    /// <code>
    /// if (await mixer.RampAsync(MixerParameter.MasterGain, 0f, TimeSpan.FromSeconds(3), Curve.EqualPower))
    ///     song.Stop();     // the room is silent
    /// </code>
    /// </example>
    public unsafe Task<bool> RampAsync(MixerParameter parameter, float target, TimeSpan duration, Curve? curve = null,
        TimeSpan? startAt = null, CancellationToken cancellationToken = default) =>
        RunRamp(ramp => NativeMethods.fa_mixer_ramp_param(Native, (int)parameter, target, ramp.DurationNs, ramp.StartNs, ramp.Native),
            duration, curve, startAt, cancellationToken);

    internal readonly unsafe struct RampCall(long durationNs, long startNs, FaRamp* native)
    {
        public long DurationNs { get; } = durationNs;
        public long StartNs { get; } = startNs;
        public FaRamp* Native { get; } = native;
    }

    /// <summary>Posts a ramp with a tag of its own through <paramref name="post"/>; the task of its end.</summary>
    internal unsafe Task<bool> RunRamp(Func<RampCall, int> post, TimeSpan duration, Curve? curve, TimeSpan? startAt, CancellationToken cancellationToken)
    {
        var (durationNs, startNs, c) = TimeConvert.RampArgs(duration, startAt, curve);
        using var lease = Lease();
        var (tag, task) = _events.AddRamp();
        try
        {
            var ramp = c.ToNative();
            ramp.Tag = tag;
            AudioException.ThrowIfFailed(post(new RampCall(durationNs, startNs, &ramp)));
            GC.KeepAlive(c);
        }
        catch
        {
            _events.RemoveRamp(tag);
            throw;
        }
        return cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;
    }

    internal float Get(MixerParameter p)
    {
        using var _ = Lease();
        AudioException.ThrowIfFailed(NativeMethods.fa_mixer_get_param(Native, (int)p, out var v));
        return v;
    }

    internal void Set(MixerParameter p, float v)
    {
        using var _ = Lease();
        AudioException.ThrowIfFailed(NativeMethods.fa_mixer_set_param(Native, (int)p, v));
    }

    internal nint Native { get; }

    /// <summary>Keeps the native mixer alive (it lives as long as its device) for one call.</summary>
    internal DeviceLease Lease() => new(Output.Handle);

    internal readonly struct DeviceLease : IDisposable
    {
        readonly DeviceHandle _h;

        public DeviceLease(DeviceHandle h)
        {
            var ok = false;
            h.DangerousAddRef(ref ok);
            if (!ok) throw new ObjectDisposedException(nameof(DjMixer));
            _h = h;
        }

        public void Dispose() => _h.DangerousRelease();
    }

    /// <summary>Removes the mics, unloads the decks (their streams stay open and are detached) and closes the device.</summary>
    public void Dispose()
    {
        if (Output.IsDisposed) return;
        foreach (var m in Mics) m.Dispose();
        foreach (var d in _decks)
        {
            try { d.Unload(force: true); }
            catch (ObjectDisposedException) { }
        }
        Output.Dispose();
    }
}

/// <summary>The crossfader of a <see cref="DjMixer"/>.</summary>
public sealed class DjCrossfader
{
    readonly DjMixer _mixer;

    internal DjCrossfader(DjMixer mixer) => _mixer = mixer;

    /// <summary>0 = side A only, 0.5 = the middle (default), 1 = side B only; changes glide over 5 ms.</summary>
    public float Position { get => _mixer.Get(MixerParameter.Crossfader); set => _mixer.Set(MixerParameter.Crossfader, value); }

    /// <summary>How the level is shared between the sides.</summary>
    public CrossfaderCurve Curve
    {
        get
        {
            using var _ = _mixer.Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_get_crossfader_curve(_mixer.Native, out var c));
            return (CrossfaderCurve)c;
        }
        set
        {
            using var _ = _mixer.Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_mixer_set_crossfader_curve(_mixer.Native, (int)value));
        }
    }

    /// <summary>Moves the crossfader to <paramref name="target"/> over <paramref name="duration"/> and returns at once.</summary>
    /// <param name="target">0 = side A .. 1 = side B.</param>
    /// <param name="duration">The move's length.</param>
    /// <param name="curve">The move's shape; defaults to <see cref="FatzMedia.Audio.Curve.Linear"/>.</param>
    /// <param name="startAt">When to start on the device clock; null starts now.</param>
    public void Ramp(float target, TimeSpan duration, Curve? curve = null, TimeSpan? startAt = null) =>
        _mixer.Ramp(MixerParameter.Crossfader, target, duration, curve, startAt);
}

/// <summary>The isolator EQ of a <see cref="DjDeck"/>: three bands split at 250 Hz and 2.5 kHz, flat at 0 dB.</summary>
public sealed class DeckEq
{
    readonly DjDeck _deck;

    internal DeckEq(DjDeck deck) => _deck = deck;

    /// <summary>The setting that silences a band (-60 dB); lower values are taken as it.</summary>
    public const float Kill = -60f;

    /// <summary>The lows (below 250 Hz) in dB, <see cref="Kill"/>..6.</summary>
    public float Low { get => _deck.Get(DeckParameter.EqLowDb); set => _deck.Set(DeckParameter.EqLowDb, value); }

    /// <summary>The mids (250 Hz to 2.5 kHz) in dB, <see cref="Kill"/>..6.</summary>
    public float Mid { get => _deck.Get(DeckParameter.EqMidDb); set => _deck.Set(DeckParameter.EqMidDb, value); }

    /// <summary>The highs (above 2.5 kHz) in dB, <see cref="Kill"/>..6.</summary>
    public float High { get => _deck.Get(DeckParameter.EqHighDb); set => _deck.Set(DeckParameter.EqHighDb, value); }
}

/// <summary>
/// A deck of a <see cref="DjMixer"/>: trim, isolator EQ, cue send, channel fader, meter and crossfader side around an
/// ordinary <see cref="AudioStream"/>. Transport stays on the stream (<see cref="AudioStream.Play"/>,
/// <see cref="AudioStream.Pause"/>, seeking, tempo and pitch).
/// </summary>
public sealed partial class DjDeck
{
    const int ParamXfaderSide = 5, ParamCue = 6;
    readonly DjMixer _mixer;
    readonly nint _deck;

    internal DjDeck(DjMixer mixer, int index, nint deck)
    {
        _mixer = mixer;
        Index = index;
        _deck = deck;
        Eq = new DeckEq(this);
    }

    /// <summary>The deck's index in <see cref="DjMixer.Decks"/>.</summary>
    public int Index { get; }

    /// <summary>The isolator EQ.</summary>
    public DeckEq Eq { get; }

    /// <summary>
    /// The stream on the deck, or null when empty. A stream leaves the deck when it is disposed, detached or played
    /// on another device or bus.
    /// </summary>
    public AudioStream? Stream
    {
        get
        {
            using var _ = _mixer.Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_deck_get_stream(_deck, out var native));
            if (field is not null && (native == 0 || field.IsDisposed || field.NativeHandle != native)) field = null;
            return field;
        }

        private set;
    }

    /// <summary>
    /// Puts <paramref name="stream"/> on the deck (from another device or deck too, keeping its position); it is not
    /// started. The deck does not own it: dispose it after unloading. Loading also shortens the stream's decode-ahead
    /// to 60 ms when it is not playing (so tempo and pitch moves are heard quickly), and the cue point goes back to
    /// the stream's <see cref="StreamMarkers.CueIn"/>.
    /// </summary>
    /// <param name="stream">The stream; null unloads.</param>
    /// <param name="force">Replace a stream that is playing and heard (fader up, crossfader not closed on its side).</param>
    /// <exception cref="AudioException"><see cref="ErrorCode.Busy"/> when the current stream is playing and heard and <paramref name="force"/> is false.</exception>
    public void Load(AudioStream? stream, bool force = false)
    {
        var old = Stream;
        if (ReferenceEquals(old, stream) && stream is not null) return;
        using (_mixer.Lease())
        {
            var sh = stream?.Handle;
            var added = false;
            try
            {
                // A reference for the call: a Dispose on another thread must not free the stream under it.
                sh?.DangerousAddRef(ref added);
                AudioException.ThrowIfFailed(NativeMethods.fa_deck_load(_deck, sh is null ? 0 : sh.DangerousGetHandle(), force ? 1u : 0u));
            }
            finally
            {
                if (added) sh!.DangerousRelease();
            }
        }
        old?.LeftDeck();
        stream?.JoinedDeck(_mixer.Output);
        Stream = stream;
    }

    /// <summary>Takes the stream off the deck (it is detached, stays open, and its deck loop is cleared).</summary>
    /// <param name="force">Unload a stream that is playing and heard.</param>
    public void Unload(bool force = false) => Load(null, force);

    /// <summary>The channel fader, linear 0..1 (default 1); changes glide over 5 ms.</summary>
    public float Gain { get => Get(DeckParameter.Gain); set => Set(DeckParameter.Gain, value); }

    /// <summary>The trim in dB, -12..12 (default 0), on top of loudness normalization.</summary>
    public float TrimDb { get => Get(DeckParameter.TrimDb); set => Set(DeckParameter.TrimDb, value); }

    /// <summary>The crossfader side; switching glides over 5 ms.</summary>
    public CrossfaderSide Side
    {
        get => (CrossfaderSide)(int)GetRaw(ParamXfaderSide);
        set => SetRaw(ParamXfaderSide, (int)value);
    }

    /// <summary>Whether the deck is sent to the headphones (before its fader).</summary>
    public bool Cue { get => GetRaw(ParamCue) != 0f; set => SetRaw(ParamCue, value ? 1f : 0f); }

    /// <summary>Ramps a deck parameter to a target and returns at once.</summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="target">The target value (clamped to the parameter's range).</param>
    /// <param name="duration">The ramp's length.</param>
    /// <param name="curve">The ramp's shape; defaults to <see cref="Curve.Linear"/>.</param>
    /// <param name="startAt">When to start on the device clock; null starts now.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> or <paramref name="startAt"/> is negative.</exception>
    public unsafe void Ramp(DeckParameter parameter, float target, TimeSpan duration, Curve? curve = null, TimeSpan? startAt = null)
    {
        var (durationNs, startNs, c) = TimeConvert.RampArgs(duration, startAt, curve);
        var ramp = c.ToNative();
        using (_mixer.Lease())
        {
            AudioException.ThrowIfFailed(NativeMethods.fa_deck_ramp_param(_deck, (int)parameter, target,
                durationNs, startNs, &ramp));
        }
        GC.KeepAlive(c);
    }

    /// <summary>
    /// Starts a ramp and completes when it is over, as <see cref="DjMixer.RampAsync"/>. It goes on while the deck is
    /// empty, paused or loaded anew.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="target">The target value (clamped to the parameter's range).</param>
    /// <param name="duration">The ramp's length.</param>
    /// <param name="curve">The ramp's shape; defaults to <see cref="Curve.Linear"/>.</param>
    /// <param name="startAt">When to start on the device clock; null starts now.</param>
    /// <param name="cancellationToken">Cancels the wait (the ramp continues).</param>
    /// <returns>True when the parameter reached <paramref name="target"/>; false when a set, another ramp or auto-mix
    /// took over before. Canceled when the mixer is disposed first.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> or <paramref name="startAt"/> is negative.</exception>
    /// <example>
    /// <code>
    /// if (await deck.RampAsync(DeckParameter.Gain, 0f, TimeSpan.FromSeconds(5)))
    ///     deck.Unload(force: true);
    /// </code>
    /// </example>
    public unsafe Task<bool> RampAsync(DeckParameter parameter, float target, TimeSpan duration, Curve? curve = null,
        TimeSpan? startAt = null, CancellationToken cancellationToken = default) =>
        _mixer.RunRamp(ramp => NativeMethods.fa_deck_ramp_param(_deck, (int)parameter, target, ramp.DurationNs, ramp.StartNs, ramp.Native),
            duration, curve, startAt, cancellationToken);

    /// <summary>
    /// The cue point in source frames (CDJ style; see <see cref="ReturnToCuePoint"/>). Default: the stream's
    /// <see cref="StreamMarkers.CueIn"/>, else 0. Setting null restores the default.
    /// </summary>
    public long? CuePoint
    {
        get
        {
            using var _ = _mixer.Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_deck_get_cue_point(_deck, out var f));
            return f;
        }
        set
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            using var _ = _mixer.Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_deck_set_cue_point(_deck, value ?? -1));
        }
    }

    /// <summary>
    /// <see cref="CuePoint"/> as a time in the stream's own sample rate; null when the deck is empty. Setting null
    /// restores the default.
    /// </summary>
    /// <exception cref="InvalidOperationException">Set on an empty deck.</exception>
    public TimeSpan? CuePointTime
    {
        get => CuePoint is { } f && Stream is { } s ? s.FramesToTime(f) : null;
        set => CuePoint = value is { } t ? RequireStream().TimeToFrames(t) : null;
    }

    AudioStream RequireStream() =>
        Stream ?? throw new InvalidOperationException("The deck is empty: load a stream first.");

    /// <summary>The CDJ cue button: pauses the deck and goes back to the <see cref="CuePoint"/>.</summary>
    /// <exception cref="AudioException"><see cref="ErrorCode.NotFound"/> when the deck is empty.</exception>
    public void ReturnToCuePoint()
    {
        using var _ = _mixer.Lease();
        AudioException.ThrowIfFailed(NativeMethods.fa_deck_cue(_deck));
    }

    /// <summary>
    /// The deck loop, or null when off. Setting one works at any time, also while playing, without a gap: it follows
    /// tempo and pitch, raises <see cref="AudioStream.Looped"/> at each turn, and <see cref="AudioStream.Position"/>
    /// reports the loop as heard. Setting an out point the deck has just passed (up to 0.5 s ago, as a "loop out"
    /// button does) loops back at once, keeping the loop's phase; one further behind jumps to the in point. Setting
    /// null turns it off (playback carries on from where it is); a seek past the out point also leaves the loop.
    /// </summary>
    /// <exception cref="AudioException"><see cref="ErrorCode.NotFound"/> when the deck is empty;
    /// <see cref="ErrorCode.NotSeekable"/> for a stream that cannot loop.</exception>
    public DeckLoop? Loop
    {
        get
        {
            using var _ = _mixer.Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_deck_get_loop(_deck, out var i, out var o));
            return o > i ? new DeckLoop(i, o) : null;
        }
        set
        {
            if (value is { } v && (v.In < 0 || v.Out <= v.In)) throw new ArgumentOutOfRangeException(nameof(value), "Out must be after In.");
            using var _ = _mixer.Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_deck_set_loop(_deck, value?.In ?? 0, value?.Out ?? 0));
        }
    }

    /// <summary><see cref="Loop"/> in time, in the stream's own sample rate; null when off.</summary>
    /// <exception cref="InvalidOperationException">Set on an empty deck.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Out is not after In.</exception>
    public DeckLoopTime? LoopTime
    {
        get => Loop is { } l && Stream is { } s ? new DeckLoopTime(s.FramesToTime(l.In), s.FramesToTime(l.Out)) : null;
        set
        {
            if (value is not { } v) { Loop = null; return; }
            var s = RequireStream();
            Loop = new DeckLoop(s.TimeToFrames(v.In), s.TimeToFrames(v.Out));
        }
    }

    /// <summary>
    /// Slip mode (a CDJ's SLIP), off by default. While it is on, <see cref="AudioStream.Reverse"/>, a deck
    /// <see cref="Loop"/> (or <see cref="LoopBeats"/>) and a <see cref="BeatJump"/> take playback elsewhere while the
    /// deck goes on counting where it would be playing (<see cref="SlipPosition"/>), at the speed it plays. When they
    /// end (the direction back and the loop off) the deck joins there, 15 ms ahead of the mix and without a gap, so it
    /// lands on the beat it would have been on. A beat jump has no end of its own: <see cref="SlipReturn"/> comes back.
    /// A seek, a cue, a stop or a load forget the slip, and so does turning slip mode off (playback carries on from
    /// where it is). Pausing pauses the count.
    /// </summary>
    public bool Slip
    {
        get
        {
            using var _ = _mixer.Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_deck_get_slip(_deck, out var on));
            return on != 0;
        }
        set
        {
            using var _ = _mixer.Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_deck_set_slip(_deck, value ? 1 : 0));
        }
    }

    /// <summary>Where the deck would be playing now (a source frame) while a <see cref="Slip"/> runs; null otherwise.</summary>
    public long? SlipPosition
    {
        get
        {
            using var _ = _mixer.Lease();
            AudioException.ThrowIfFailed(NativeMethods.fa_deck_get_slip_position(_deck, out var frame));
            return frame < 0 ? null : frame;   // FA_FRAMES_UNSET
        }
    }

    /// <summary><see cref="SlipPosition"/> as a time in the stream's own sample rate.</summary>
    public TimeSpan? SlipPositionTime => SlipPosition is { } f && Stream is { } s ? s.FramesToTime(f) : null;

    /// <summary>
    /// Ends a running <see cref="Slip"/> now: the reverse and the deck loop end too, and the deck joins to where it
    /// would be playing. Does nothing when no slip runs.
    /// </summary>
    public void SlipReturn()
    {
        using var _ = _mixer.Lease();
        AudioException.ThrowIfFailed(NativeMethods.fa_deck_slip_return(_deck));
    }

    /// <summary>
    /// The deck's channel meter: peak and RMS after trim, EQ and fader, before the crossfader, as heard now. The
    /// first call starts measuring, so it reads silence.
    /// </summary>
    /// <param name="window">Length of the measurement window; defaults to 50 ms, at most about 1 s.</param>
    /// <returns>Levels for left and right.</returns>
    public StreamLevels GetLevels(TimeSpan? window = null)
    {
        var peak = new float[2];
        var rms = new float[2];
        GetLevels(peak, rms, window);
        return new StreamLevels(peak, rms);
    }

    /// <summary>Like <see cref="GetLevels(TimeSpan?)"/>, into your own buffers (no allocation per call).</summary>
    /// <param name="peak">Receives the left and right peaks (at least 2 values).</param>
    /// <param name="rms">Receives the left and right RMS values (at least 2 values).</param>
    /// <param name="window">Length of the measurement window; defaults to 50 ms, at most about 1 s.</param>
    /// <exception cref="ArgumentException">A span shorter than 2.</exception>
    public unsafe void GetLevels(Span<float> peak, Span<float> rms, TimeSpan? window = null)
    {
        if (peak.Length < 2 || rms.Length < 2) throw new ArgumentException("Room for left and right is needed.", peak.Length < 2 ? nameof(peak) : nameof(rms));
        using var _ = _mixer.Lease();
        fixed (float* pp = peak)
        fixed (float* pr = rms)
        {
            AudioException.ThrowIfFailed(NativeMethods.fa_deck_get_levels(
                _deck, TimeConvert.ToNanoseconds(window ?? StreamLevels.DefaultWindow), pp, pr, 2));
        }
    }

    internal float Get(DeckParameter p) => GetRaw((int)p);

    internal void Set(DeckParameter p, float v) => SetRaw((int)p, v);

    float GetRaw(int p)
    {
        using var _ = _mixer.Lease();
        AudioException.ThrowIfFailed(NativeMethods.fa_deck_get_param(_deck, p, out var v));
        return v;
    }

    void SetRaw(int p, float v)
    {
        using var _ = _mixer.Lease();
        AudioException.ThrowIfFailed(NativeMethods.fa_deck_set_param(_deck, p, v));
    }
}
