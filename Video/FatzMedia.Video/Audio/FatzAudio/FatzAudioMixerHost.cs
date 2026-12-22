using System.Diagnostics.CodeAnalysis;
using FatzMedia.Video.Core.Threading;
using Fa = global::FatzMedia.Audio;

namespace FatzMedia.Video.Audio;

/// <summary>
/// One mixer with two decks that players share: one output for the room, headphones beside it, one limiter. The
/// application creates it, gives each player a deck (<see cref="Decks"/>) and disposes it after the players.
/// </summary>
/// <remarks>
/// <para><b>The sound stays where it was put.</b> The mixer plays on the device it was given and never moves to another
/// by itself. When that device goes away the output is silent and <see cref="DeviceChanged"/> says so; the songs stay on
/// their decks and stand still. When the same device is there again the event says that too, and one call to
/// <see cref="TryReopenOutput"/> plays on from the same place.</para>
/// <para><b>Lifetime.</b> Dispose the players first. When the mixer is disposed under a player, its song stops and
/// play is refused from then on, as after losing a device without fallback; nothing crashes, and the audio engine is
/// freed with the last player.</para>
/// <para><b>Normalization</b> is one gain per song and one limiter, on the whole mix (always on, also with normalization
/// off). A player's <c>Normalize</c> switch counts for the mixer: songs are normalized while no player on it has the
/// switch off.</para>
/// <para>Thread-safe. <see cref="DeviceChanged"/> is raised on a background thread, and handlers may call the mixer.</para>
/// </remarks>
/// <example>
/// <code>
/// using var mixer = new FatzAudioMixerHost(new FatzAudioMixerOptions
/// {
///     OutputDeviceId = speakers.Id,
///     CueMode = AudioMixerCueMode.SecondDevice,
///     CueDeviceId = headphones.Id,
/// });
/// if (!mixer.IsCueAvailable)
///     ShowWarning(mixer.CueProblem);
/// mixer.DeviceChanged += (sender, e) =>
/// {
///     if (e is { Output: AudioMixerOutput.Master, Change: AudioMixerDeviceChange.Returned })
///         mixer.TryReopenOutput(out _);   // or ask the user first
/// };
/// var left = await Player.CreateAsync(new MediaPlayerConfiguration { AudioEngineFactory = mixer.Decks[0] }, nativePaths, platform);
/// </code>
/// </example>
public sealed class FatzAudioMixerHost : IDisposable
{
    const string Category = "FatzAudioMixer";
    const string NoneChosen = "No headphones are chosen.";
    const string NoSecondDevice = "This mixer was made without headphones on a device of their own.";
    static readonly TimeSpan DefaultWatchInterval = TimeSpan.FromSeconds(1);
    static readonly TimeSpan SimulatedWatchInterval = TimeSpan.FromMilliseconds(20);

    readonly Func<IReadOnlyList<Fa.AudioDeviceInfo>> _listDevices;
    readonly TimeSpan _watchInterval;
    readonly NormalizationOptions _normalization;
    readonly AudioMixerCueMode _cueMode;
    readonly SerialEventDispatcher _events = new("FatzAudioMixerHost", TimeSpan.FromSeconds(1));

    // One device operation at a time (open, move, look at the list, close) for the room's output, and one for the headphones:
    // either can take seconds (Bluetooth), and the room never waits for the headphones. Taken before _state, never inside it;
    // _outputGate first when both are. Nothing but device operations may take them.
    readonly Lock _outputGate = new();
    readonly Lock _cueGate = new();
    // Guards the fields below; never held during a native device call or while calling a player or a handler.
    readonly Lock _state = new();
    readonly OutputSlot _master = new(AudioMixerOutput.Master);
    readonly OutputSlot _cue = new(AudioMixerOutput.Cue);
    readonly MixerDeckLease?[] _leases = new MixerDeckLease?[2];
    readonly MixerFader _masterFader;
    readonly MixerFader[] _deckFaders;
    // Made once: a meter reads them every frame.
    readonly LevelReader _masterLevels;
    readonly LevelReader[] _deckLevels;
    readonly LevelReader _cueLevels;
    // Held while a deck changes between the room and the headphones (its fader and its cue switch belong together), and for
    // the headphones' volume.
    readonly Lock _routeGate = new();
    readonly bool[] _cued = new bool[2];
    readonly SimulatedAudioDevices? _simulated;
    EventHandler<AudioMixerDeviceEventArgs>? _deviceChanged;
    bool _cueProblemUnreported;
    // Headphones were asked for, but the mixer had to be made without any: nothing can open them later.
    bool _mixerHasNoCue;
    Timer? _watch;
    bool _disposed;
    bool _mixerClosed;

    /// <summary>Opens the mixer on its devices. Headphones that can't be had leave it without them (<see cref="CueProblem"/>).</summary>
    /// <param name="options">The devices, the buffers and the loudness; <see langword="null"/> is the system default device without headphones.</param>
    /// <exception cref="InvalidOperationException">The room's device was not found or could not be opened.</exception>
    /// <exception cref="DllNotFoundException">The FatzAudio native library is missing.</exception>
    public FatzAudioMixerHost(FatzAudioMixerOptions? options = null)
        : this(
            options,
            nullOutput: options?.SimulatedDevices is not null,
            options?.SimulatedDevices is { } simulated ? simulated.List : null,
            options?.SimulatedDevices is null ? null : SimulatedWatchInterval)
    {
    }

    /// <summary>For tests: FatzAudio's null output, a device list of the test's own, and a faster look at it.</summary>
    internal FatzAudioMixerHost(
        FatzAudioMixerOptions? options,
        bool nullOutput,
        Func<IReadOnlyList<Fa.AudioDeviceInfo>>? listDevices = null,
        TimeSpan? watchInterval = null)
    {
        options ??= new FatzAudioMixerOptions();
        _normalization = options.Normalization;
        _cueMode = options.CueMode;
        _watchInterval = watchInterval ?? DefaultWatchInterval;
        Engine = Fa.AudioEngine.Create(new Fa.AudioEngineOptions
        {
            NullOutput = nullOutput,
            CacheDirectory = FatzAudioEngine.EnsureCacheDirectory(FatzAudioMappings.ResolveCacheDirectory(_normalization.CacheDirectory)),
        });
        try
        {
            _listDevices = listDevices ?? (() => Engine.ListDevices(Fa.DeviceKind.Playback));
            Engine.SetLimiter(Fa.LimiterMode.Auto, _normalization.TruePeakCeilingDbtp);
            ApplyNormalization(on: true);
            Mixer = Open(options);
        }
        catch
        {
            Engine.Dispose();
            _events.Dispose();
            throw;
        }

        foreach (var deck in Mixer.Decks)
            deck.Side = Fa.CrossfaderSide.Thru; // on the crossfader's sides each deck would play 3 dB down
        _masterLevels = Mixer.Output.GetLevels;
        _cueLevels = Mixer.GetCueLevels;
        _deckLevels = [.. Mixer.Decks.Select(static deck => (LevelReader)deck.GetLevels)];
        _masterFader = new MixerFader(
            () => Mixer.MasterGain,
            volume => Mixer.MasterGain = volume,
            (volume, duration, curve) => Mixer.RampAsync(Fa.MixerParameter.MasterGain, volume, duration, curve));
        _deckFaders = [.. Mixer.Decks.Select(static deck => new MixerFader(
            () => deck.Gain,
            volume => deck.Gain = volume,
            (volume, duration, curve) => deck.RampAsync(Fa.DeckParameter.Gain, volume, duration, curve)))];
        Decks = [new FatzAudioMixerDeck(this, 0), new FatzAudioMixerDeck(this, 1)];
        if (_cue.Waiting)
            StartWatch();
        _simulated = options.SimulatedDevices;
        _simulated?.Disconnected += OnSimulatedLoss;
        DiagnosticRouter.Raise(MediaDiagnosticLevel.Info, Category, $"Mixer open on {_master.Name}; headphones: {(_cueMode == AudioMixerCueMode.None ? "none" : _cue.Problem ?? _cue.Name ?? _cueMode.ToString())}.");
    }

    /// <summary>Gets the two decks. Give one to a player as its <c>AudioEngineFactory</c>.</summary>
    public IReadOnlyList<FatzAudioMixerDeck> Decks { get; }

    /// <summary>
    /// Gets or sets the volume of the whole mix in the room, 0 to 1, before the limiter. 1 by default. Setting it ends a move
    /// (<see cref="FadeMasterVolumeAsync"/>); while one runs, this is where it is.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Set after <see cref="Dispose"/>.</exception>
    public double MasterVolume
    {
        get => _masterFader.Volume;
        set
        {
            ThrowIfDisposed();
            _masterFader.Set(value);
        }
    }

    /// <summary>
    /// Gets or sets the volume of the headphones, 0 to 1; 1 by default. The room never hears a difference. It can be set at any
    /// time, also without headphones, and stays when they change.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Set after <see cref="Dispose"/>.</exception>
    public double CueVolume
    {
        get => Volatile.Read(ref field);
        set
        {
            ThrowIfDisposed();
            value = Math.Clamp(double.IsFinite(value) ? value : 0, 0, 1);
            lock (_routeGate)
            {
                Mixer.CueGain = (float)value;
                Volatile.Write(ref field, value);
            }
        }
    } = 1;

    /// <summary>Gets the id of the room's chosen device, also while it is away. Never the system default's <see langword="null"/>.</summary>
    public string? OutputDeviceId => Read(static host => host._master.Id);

    /// <summary>
    /// Gets the id of the chosen headphones, also while they are away (the name they were asked for by, when they were
    /// never found); <see langword="null"/> when none are chosen, or without headphones on a device of their own.
    /// </summary>
    public string? CueDeviceId => Read(static host => host._cue.Id ?? host._cue.Wanted);

    /// <summary>Gets whether the room's output is open on its device.</summary>
    public bool IsOutputAvailable => OutputProblem is null;

    /// <summary>Gets why the room hears nothing, as a sentence to show; <see langword="null"/> when its output is open.</summary>
    public string? OutputProblem => Read(static host => host.ClosedProblem ?? host._master.Problem);

    /// <summary>Gets whether the headphones can be used.</summary>
    public bool IsCueAvailable => CueProblem is null;

    /// <summary>
    /// Gets why there are no headphones, as a sentence to show (they are the room's own device, not there, went away, or
    /// none were asked for); <see langword="null"/> when they can be used.
    /// </summary>
    public string? CueProblem => Read(static host => host.ClosedProblem
        ?? host._cue.Problem
        ?? (host._cueMode switch
        {
            AudioMixerCueMode.None => "This mixer was made without headphones.",
            AudioMixerCueMode.SecondDevice => null,
            _ => host._master.Problem, // on the room's device: with it, and gone with it
        }));

    /// <summary>
    /// Raised when an output loses its device, when that device can be opened again, and when an output is opened. After
    /// a loss the device list is looked at once a second until the device is there. A mixer that opened without its
    /// headphones tells the first handler added. On a background thread, one at a time.
    /// </summary>
    public event EventHandler<AudioMixerDeviceEventArgs>? DeviceChanged
    {
        add
        {
            AudioMixerDeviceEventArgs? unavailable = null;
            lock (_state)
            {
                _deviceChanged += value;
                if (_cueProblemUnreported && _cue.Problem is { } problem)
                    unavailable = _cue.Event(AudioMixerDeviceChange.Unavailable, problem);
                _cueProblemUnreported = false;
            }

            if (unavailable is not null)
                Post(unavailable);
        }

        remove
        {
            lock (_state)
                _deviceChanged -= value;
        }
    }

    string? ClosedProblem => _disposed ? "The mixer was closed." : null;

    /// <summary>The mixer, for tests.</summary>
    internal Fa.DjMixer Mixer { get; }

    /// <summary>
    /// Reads the live levels of the whole mix for a level meter: what the room hears, after both decks,
    /// <see cref="MasterVolume"/> and the limiter. One deck's are <see cref="FatzAudioMixerDeck.TryGetLevels"/>. Cheap enough
    /// for every frame of the user interface: it allocates nothing and does not wait while the mixer opens a device.
    /// </summary>
    /// <param name="levels">The levels; silence when nothing plays, while the output is lost, or on false.</param>
    /// <returns>False only after <see cref="Dispose"/>. The first read starts measuring, so it reads silence.</returns>
    public bool TryGetMasterLevels(out AudioOutputLevels levels) => TryRead(_masterLevels, out levels);

    /// <summary>
    /// Reads the live levels of the headphones for a level meter: every deck that is sent there
    /// (<see cref="FatzAudioMixerDeck.TrySetRoute"/>), after <see cref="CueVolume"/>. The room's sound is never in it. A deck in
    /// the headphones only shows here and not in its own levels, which are after its fader. As cheap as
    /// <see cref="TryGetMasterLevels"/>.
    /// </summary>
    /// <param name="levels">The levels; silence when nothing plays there, without headphones, while the room's output is lost, or on false.</param>
    /// <returns>False only after <see cref="Dispose"/>. The first read starts measuring, so it reads silence.</returns>
    public bool TryGetCueLevels(out AudioOutputLevels levels) => TryRead(_cueLevels, out levels);

    /// <summary>
    /// Moves <see cref="MasterVolume"/> to a volume over a time and completes when it is over. The mixer runs the move, exact to
    /// the sample, whatever is on the decks. It starts from where the volume is, also in the middle of another move, without a
    /// click. While the room's output is lost it stands still with the songs, and goes on once the output is opened again.
    /// </summary>
    /// <param name="volume">The volume to move to, 0 to 1.</param>
    /// <param name="duration">How long it takes; zero sets the volume at once.</param>
    /// <param name="curve">The shape of the move.</param>
    /// <param name="cancellationToken">Stops the move: the volume stays where it is.</param>
    /// <returns>True when the volume got there; false when the move was cancelled, or ended by another move, by setting
    /// <see cref="MasterVolume"/> or by <see cref="Dispose"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is negative, or an unknown <paramref name="curve"/>.</exception>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    /// <example>
    /// <code>
    /// if (await mixer.FadeMasterVolumeAsync(0, TimeSpan.FromSeconds(3), AudioVolumeCurve.EqualPower))
    ///     ShowBreakScreen();
    /// </code>
    /// </example>
    public Task<bool> FadeMasterVolumeAsync(double volume, TimeSpan duration, AudioVolumeCurve curve = AudioVolumeCurve.Linear, CancellationToken cancellationToken = default) =>
        FadeAsync(_masterFader, volume, duration, curve, cancellationToken);

    /// <summary>
    /// Opens the room's output on its chosen device again after it was lost: the songs play on from where they stood, and
    /// nothing else moves. Does nothing when the output is open.
    /// </summary>
    /// <param name="problem">Why it stays silent, as a sentence to show; <see langword="null"/> on success.</param>
    /// <returns>Whether the output is open.</returns>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    public bool TryReopenOutput([NotNullWhen(false)] out string? problem)
    {
        lock (_outputGate)
        {
            ThrowIfDisposed();
            problem = null;
            return IsOutputAvailable || OpenChosen(_master, out problem);
        }
    }

    /// <summary>
    /// Opens the chosen headphones again after they were lost, or were not to be had when the mixer opened. The room
    /// plays on untouched. Does nothing when they are open.
    /// </summary>
    /// <param name="problem">Why there are still none, as a sentence to show; <see langword="null"/> on success.</param>
    /// <returns>Whether the headphones can be used.</returns>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    public bool TryReopenCue([NotNullWhen(false)] out string? problem)
    {
        lock (_cueGate)
        {
            ThrowIfDisposed();
            problem = null;
            if (IsCueAvailable)
                return true;

            if (_cueMode == AudioMixerCueMode.SecondDevice && !_mixerHasNoCue && Read(static host => host._cue.IsChosen))
                return OpenChosen(_cue, out problem);

            problem = CueProblem ?? NoSecondDevice;
            return false;
        }
    }

    /// <summary>Moves the room's sound to another device; the songs play on after a short gap. The headphones stay where they are.</summary>
    /// <param name="deviceId">As <see cref="FatzAudioMixerOptions.OutputDeviceId"/>: an id, a name, or <see langword="null"/> for the device that is the system default now.</param>
    /// <param name="problem">Why it did not move, as a sentence to show; <see langword="null"/> on success. The sound then stays where it was.</param>
    /// <returns>Whether the room's output is open on the device.</returns>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    public bool TrySetOutputDevice(string? deviceId, [NotNullWhen(false)] out string? problem) => TryChoose(_master, deviceId, out problem);

    /// <summary>
    /// Moves the headphones to another device, or closes them. The room plays on untouched, and a deck in the headphones only
    /// (<see cref="AudioMixerDeckRoute.CueOnly"/>) stays out of the room.
    /// </summary>
    /// <remarks>
    /// Opening headphones can take seconds (Bluetooth), so don't call this, or <see cref="TryReopenCue"/>, on a UI thread. Only
    /// they and <see cref="Dispose"/> wait for it: the room, the decks, their players and <see cref="TryReopenOutput"/> don't.
    /// The headphones that are open play on until the others are, and stay when those won't open.
    /// </remarks>
    /// <param name="deviceId">As <see cref="FatzAudioMixerOptions.CueDeviceId"/>: an id, a name, or <see langword="null"/> (or an
    /// empty one) for no headphones. Their device is then free, for the room too; <see cref="IsCueAvailable"/> is false,
    /// <see cref="CueProblem"/> says that none are chosen, and no <see cref="DeviceChanged"/> is raised. Naming a device later
    /// opens headphones again.</param>
    /// <param name="problem">Why they did not move, as a sentence to show; <see langword="null"/> on success.</param>
    /// <returns>Whether the headphones are open on the device, or closed for none; always false for a mixer made without <see cref="AudioMixerCueMode.SecondDevice"/>.</returns>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    public bool TrySetCueDevice(string? deviceId, [NotNullWhen(false)] out string? problem)
    {
        if (_cueMode == AudioMixerCueMode.SecondDevice && !_mixerHasNoCue)
        {
            if (!string.IsNullOrWhiteSpace(deviceId))
                return TryChoose(_cue, deviceId, out problem);

            CloseCue();
            problem = null;
            return true;
        }

        ThrowIfDisposed();
        problem = _mixerHasNoCue ? CueProblem ?? NoSecondDevice : NoSecondDevice;
        return false;
    }

    /// <summary>Stops the sound and closes the devices. Dispose the players on the decks first (see the remarks).</summary>
    public void Dispose()
    {
        Timer? watch;
        MixerDeckLease?[] leases;
        lock (_state)
        {
            if (_disposed)
                return;

            _disposed = true;
            (watch, _watch) = (_watch, null);
            leases = [.. _leases];
        }

        watch?.Dispose();
        _simulated?.Disconnected -= OnSimulatedLoss;
        foreach (var lease in leases)
            lease?.OnMixerClosed();
        _masterFader.Close();
        foreach (var fader in _deckFaders)
            fader.Close();
        lock (_outputGate)
        {
            // Headphones may be opening still: the room is silent before the wait for them.
            try
            {
                Mixer.Output.Stop();
            }
            catch (Fa.AudioException)
            {
                // Its device went away: silent already.
            }

            lock (_cueGate)
                Mixer.Dispose();
        }

        _events.Dispose();

        bool last;
        lock (_state)
        {
            _mixerClosed = true;
            last = _leases.All(static lease => lease is null);
        }

        if (last)
            Engine.Dispose();
    }

    /// <summary>The mixer's own engine. Internal for tests: <see cref="Fa.AudioEngine.SimulateOpenTime"/>.</summary>
    internal Fa.AudioEngine Engine { get; }

    internal MixerFader Fader(int index) => _deckFaders[index];

    internal Task<bool> FadeAsync(MixerFader fader, double volume, TimeSpan duration, AudioVolumeCurve curve, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return fader.MoveAsync(volume, duration, curve, cancellationToken);
    }

    internal AudioMixerDeckRoute GetRoute(int index) =>
        _deckFaders[index].IsClosed ? AudioMixerDeckRoute.CueOnly
        : Volatile.Read(ref _cued[index]) ? AudioMixerDeckRoute.RoomAndCue
        : AudioMixerDeckRoute.Room;

    internal bool TrySetRoute(int index, AudioMixerDeckRoute route, [NotNullWhen(false)] out string? problem)
    {
        ThrowIfDisposed();
        if (route is < AudioMixerDeckRoute.Room or > AudioMixerDeckRoute.CueOnly)
            throw new ArgumentOutOfRangeException(nameof(route), route, "Unknown route.");

        // The headphones run on the room's clock: without its output they are silent.
        problem = route == AudioMixerDeckRoute.Room ? null : CueProblem ?? OutputProblem;
        if (problem is not null)
            return false;

        SetRoute(index, route);
        return true;
    }

    /// <summary>The player left the deck: the next one is heard in the room.</summary>
    internal void ResetRoute(int index) => SetRoute(index, AudioMixerDeckRoute.Room);

    // The room's side first when it closes and last when it opens.
    void SetRoute(int index, AudioMixerDeckRoute route)
    {
        lock (_routeGate)
        {
            if (route == AudioMixerDeckRoute.CueOnly)
                _deckFaders[index].IsClosed = true;
            Mixer.Decks[index].Cue = route != AudioMixerDeckRoute.Room;
            Volatile.Write(ref _cued[index], route != AudioMixerDeckRoute.Room);
            if (route != AudioMixerDeckRoute.CueOnly)
                _deckFaders[index].IsClosed = false;
        }
    }

    internal bool TryGetDeckLevels(int index, out AudioOutputLevels levels) => TryRead(_deckLevels[index], out levels);

    delegate void LevelReader(Span<float> peak, Span<float> rms, TimeSpan? window);

    static bool TryRead(LevelReader read, out AudioOutputLevels levels)
    {
        Span<float> peak = stackalloc float[2];
        Span<float> rms = stackalloc float[2];
        try
        {
            read(peak, rms, null);
        }
        catch (Exception ex) when (ex is Fa.AudioException or ObjectDisposedException)
        {
            levels = default;
            return false;
        }

        levels = new AudioOutputLevels(peak[0], peak[1], rms[0], rms[1]);
        return true;
    }

    internal bool IsTaken(int index)
    {
        lock (_state)
            return _leases[index] is not null;
    }

    internal MixerDeckLease Take(int index)
    {
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_leases[index] is not null)
                throw new InvalidOperationException($"Deck {index + 1} of the mixer is in use by another player: dispose that player first.");

            return _leases[index] = new MixerDeckLease(this, Engine, Mixer, _deckFaders[index], index, _normalization);
        }
    }

    internal void Release(MixerDeckLease lease)
    {
        bool last;
        lock (_state)
        {
            if (!ReferenceEquals(_leases[lease.Index], lease))
                return;

            _leases[lease.Index] = null;
            last = _mixerClosed && _leases.All(static other => other is null);
            if (!last)
                ApplyNormalizationLocked();
        }

        if (last)
            Engine.Dispose();
    }

    /// <summary>FatzAudio's normalization is per engine: on while no player on the mixer has it off.</summary>
    internal void SetNormalize(MixerDeckLease lease, bool on)
    {
        lock (_state)
        {
            lease.Normalize = on;
            ApplyNormalizationLocked();
        }
    }

    /// <summary>For tests: what FatzAudio's notice of a lost output does.</summary>
    internal void OnLost(AudioMixerOutput output) => OnLost(output == AudioMixerOutput.Master ? _master : _cue);

    // As unplugging does it: the output on the device is silent and closed, then the notice comes.
    void OnSimulatedLoss(string deviceId)
    {
        if (Read(host => host._master.Id == deviceId || host._master.OpeningId == deviceId))
        {
            lock (_outputGate)
            {
                if (Read(host => !host._disposed && host._master.Problem is null && host._master.Id == deviceId))
                {
                    Mixer.Output.Stop();
                    OnLost(_master);
                }
            }
        }

        if (Read(host => host._cue.Id == deviceId || host._cue.OpeningId == deviceId))
        {
            lock (_cueGate)
            {
                if (Read(host => !host._disposed && host._cue.Problem is null && host._cue.IsOnDevice && host._cue.Id == deviceId))
                {
                    Mixer.CloseCueDevice();
                    OnLost(_cue);
                }
            }
        }
    }

    void ApplyNormalizationLocked()
    {
        try
        {
            ApplyNormalization(_leases.All(static lease => lease?.Normalize ?? true));
        }
        catch (Exception ex) when (ex is Fa.AudioException or ObjectDisposedException)
        {
            DiagnosticRouter.Raise(MediaDiagnosticLevel.Warning, Category, $"Normalization could not be set: {ex.Message}", innerException: ex);
        }
    }

    void ApplyNormalization(bool on) =>
        Engine.SetNormalization(on ? Fa.NormalizeMode.Track : Fa.NormalizeMode.Off, _normalization.TargetLufs);

    Fa.DjMixer Open(FatzAudioMixerOptions options)
    {
        var devices = _listDevices();
        var output = Resolve(devices, options.OutputDeviceId)
            ?? throw new InvalidOperationException($"{NotFound("The room's output device", options.OutputDeviceId)} Devices: {string.Join(", ", devices.Select(static device => $"'{device.Name}'"))}.");
        _master.Choose(output);

        // A device without an id (Android's only one) can't be told from the default, so it can't be kept to.
        var pinned = !string.IsNullOrEmpty(output.Id);
        if (_cueMode == AudioMixerCueMode.SecondDevice)
            _cue.Wanted = options.CueDeviceId;
        var cue = _cueMode switch
        {
            AudioMixerCueMode.Channels34 => Fa.CueOutput.Channels34,
            AudioMixerCueMode.SplitCable => Fa.CueOutput.Split,
            // Opened below, so a refusal says why and never keeps the room silent.
            AudioMixerCueMode.SecondDevice when pinned => Fa.CueOutput.Device(null),
            _ => Fa.CueOutput.None,
        };
        Fa.DjMixer mixer;
        try
        {
            try
            {
                mixer = Create(cue);
            }
            catch (Fa.AudioException ex) when (_cueMode != AudioMixerCueMode.None && ex.ErrorCode is Fa.ErrorCode.NotEnoughChannels or Fa.ErrorCode.NotImplemented)
            {
                _cue.Problem = ex.ErrorCode == Fa.ErrorCode.NotEnoughChannels
                    ? $"{output.Name} has no outputs 3 and 4 for the headphones: make the mixer again on a device that has them."
                    : "This system can't play the headphones that way.";
                _mixerHasNoCue = true;
                mixer = Create(Fa.CueOutput.None);
            }
        }
        catch (Exception ex) when (ex is Fa.AudioException or ArgumentException)
        {
            throw new InvalidOperationException($"The mixer could not be opened on {output.Name}: {ex.Message}", ex);
        }

        if (_cueMode == AudioMixerCueMode.SecondDevice && _cue.Problem is null)
        {
            if (!pinned)
                (_cue.Problem, _mixerHasNoCue) = ("This system's output devices have no ids, so headphones can't be told from the room's output.", true);
            else if (string.IsNullOrWhiteSpace(options.CueDeviceId))
                _cue.Problem = NoneChosen;
            else if (Resolve(devices, options.CueDeviceId) is not { } headphones)
                (_cue.Problem, _cue.Waiting) = (NotFound("The headphones", options.CueDeviceId), true);
            else
                OpenCueAtStart(mixer, headphones);
        }

        _cueProblemUnreported = _cue.Problem is not null and not NoneChosen;
        if (_cueProblemUnreported)
            DiagnosticRouter.Raise(MediaDiagnosticLevel.Warning, Category, $"The mixer opened without headphones: {_cue.Problem}");
        return mixer;

        Fa.DjMixer Create(Fa.CueOutput headphones)
        {
            var created = Engine.CreateDjMixer(new Fa.DjMixerOptions
            {
                Output = pinned ? output : null,
                Cue = headphones,
                Latency = options.LatencyMode switch
                {
                    AudioMixerLatencyMode.Low => Fa.LatencyMode.Low,
                    AudioMixerLatencyMode.Exclusive => Fa.LatencyMode.Exclusive,
                    _ => Fa.LatencyMode.Normal,
                },
                NoFallback = pinned,
                CueOptional = _cueMode == AudioMixerCueMode.SecondDevice && !ReferenceEquals(headphones, Fa.CueOutput.None),
            });

            // At once: a notice raised with no handler is gone, and a device can go while the headphones open.
            created.OutputLost += (_, _) => OnLost(_master);
            created.CueLost += (_, _) => OnCueLost(created);
            return created;
        }
    }

    void OpenCueAtStart(Fa.DjMixer mixer, Fa.AudioDeviceInfo headphones)
    {
        _cue.Choose(headphones);
        if (headphones.Id == _master.Id)
        {
            _cue.Problem = SameDevice(headphones.Name);
            return;
        }

        _cue.IsOnDevice = true;
        try
        {
            mixer.SetCueDevice(headphones);
        }
        catch (Fa.AudioException ex)
        {
            _cue.Problem = WontOpen(headphones.Name, ex);
            _cue.WaitAfterFailure(_watchInterval);
        }
    }

    void CloseCue()
    {
        lock (_cueGate)
        {
            ThrowIfDisposed();
            lock (_state)
            {
                // First, so a loss that is told meanwhile finds no headphones to lose.
                _cue.Forget();
                _cue.Problem = NoneChosen;
                _cueProblemUnreported = false;
            }

            Mixer.CloseCueDevice();
        }

        DiagnosticRouter.Raise(MediaDiagnosticLevel.Info, Category, "The headphones were closed: none are chosen.");
    }

    // Caller holds the output's gate. By id: the same device, wherever the default went meanwhile.
    bool OpenChosen(OutputSlot slot, [NotNullWhen(false)] out string? problem)
    {
        var (id, wanted) = Read(_ => (slot.Id, slot.Wanted));
        var devices = ReadDevices();
        var device = string.IsNullOrEmpty(id) ? Resolve(devices, wanted) : devices.FirstOrDefault(listed => listed.Id == id);
        if (device is not null)
            return OpenOn(slot, device, out problem);

        lock (_state)
            slot.Waiting = true;
        StartWatch();
        problem = $"{slot.Name ?? wanted ?? "The device"} is not connected.";
        return false;
    }

    bool TryChoose(OutputSlot slot, string? deviceId, [NotNullWhen(false)] out string? problem)
    {
        lock (GateOf(slot))
        {
            ThrowIfDisposed();
            if (Resolve(ReadDevices(), deviceId) is not { } device)
            {
                problem = NotFound("The device", deviceId);
                return false;
            }

            problem = null;
            return (Read(_ => slot.Problem is null && slot.Id == device.Id)) || OpenOn(slot, device, out problem);
        }
    }

    Lock GateOf(OutputSlot slot) => ReferenceEquals(slot, _master) ? _outputGate : _cueGate;

    // Caller holds the output's gate.
    bool OpenOn(OutputSlot slot, Fa.AudioDeviceInfo device, [NotNullWhen(false)] out string? problem)
    {
        var isMaster = ReferenceEquals(slot, _master);
        // Headphones that were refused are not on the device they were asked for: it is free for the room.
        // The other output may be opening at this moment: its device counts from here on, as this one does for it.
        lock (_state)
        {
            var other = isMaster ? _cue : _master;
            var taken = other.OpeningId == device.Id || (other.Id == device.Id && (!isMaster || other.IsOnDevice));
            if (_cueMode == AudioMixerCueMode.SecondDevice && taken)
            {
                problem = SameDevice(device.Name);
                return false;
            }

            slot.OpeningId = device.Id;
        }

        try
        {
            return OpenClaimed(slot, device, out problem);
        }
        finally
        {
            lock (_state)
                slot.OpeningId = null;
        }
    }

    // OpenOn's: the device is claimed. No lock but the output's gate is held while it opens.
    bool OpenClaimed(OutputSlot slot, Fa.AudioDeviceInfo device, [NotNullWhen(false)] out string? problem)
    {
        var isMaster = ReferenceEquals(slot, _master);
        try
        {
            if (isMaster)
                Mixer.SetOutputDevice(device);
            else
                Mixer.SetCueDevice(device);
        }
        catch (Exception ex) when (ex is Fa.AudioException or ArgumentException)
        {
            problem = WontOpen(device.Name, ex);
            // A refused move leaves the room playing where it was, and the headphones that were open. Without any open,
            // the ones that would not open are the chosen ones now (and FatzAudio keeps the room off them).
            var closed = isMaster ? !Mixer.Output.IsStarted : ex is Fa.AudioException { ErrorCode: Fa.ErrorCode.Device } && !Mixer.IsCueOpen;
            if (closed)
            {
                lock (_state)
                {
                    if (!isMaster)
                    {
                        slot.Choose(device);
                        slot.IsOnDevice = true;
                    }

                    slot.Problem = problem;
                    slot.WaitAfterFailure(_watchInterval);
                }

                StartWatch();
            }

            DiagnosticRouter.Raise(MediaDiagnosticLevel.Warning, Category, problem, innerException: ex);
            return false;
        }

        AudioMixerDeviceEventArgs opened;
        var watch = false;
        lock (_state)
        {
            slot.Choose(device);
            slot.IsOnDevice = !isMaster;
            slot.Problem = null;
            slot.Waiting = false;
            slot.ForgetFailures();
            // Headphones refused for being the room's device can be had now.
            if (isMaster && _cueMode == AudioMixerCueMode.SecondDevice && _cue is { Problem: not null, IsOnDevice: false, Id: { } cueId } && cueId != device.Id)
                watch = _cue.Waiting = true;
            opened = slot.Event(AudioMixerDeviceChange.Opened, isMaster ? $"The room plays on {device.Name}." : $"The headphones are {device.Name}.");
        }

        if (watch)
            StartWatch();
        Report(opened, MediaDiagnosticLevel.Info);
        if (isMaster && _cueMode == AudioMixerCueMode.Channels34 && !_mixerHasNoCue)
            OnCueChannels(Mixer.CueChannel is not null, device.Name);
        // Gone again before it was noted as open: that notice is overwritten. (One that came after is noted already.)
        if ((isMaster ? !Mixer.Output.IsStarted : !Mixer.IsCueOpen) && Read(_ => slot.Problem is null))
            OnLost(slot);
        problem = null;
        return true;
    }

    /// <summary>
    /// The room moved to a device with or without outputs 3 and 4, and the headphones on them with it. Internal for tests:
    /// FatzAudio's null output has as many outputs as it is asked for.
    /// </summary>
    internal void OnCueChannels(bool available, string roomDevice)
    {
        AudioMixerDeviceEventArgs change;
        lock (_state)
        {
            if (available == _cue.Problem is null)
                return;

            _cue.Problem = available ? null : $"{roomDevice} has no outputs 3 and 4 for the headphones.";
            change = _cue.Event(
                available ? AudioMixerDeviceChange.Opened : AudioMixerDeviceChange.Lost,
                _cue.Problem ?? $"The headphones are on outputs 3 and 4 of {roomDevice}.");
        }

        Report(change, available ? MediaDiagnosticLevel.Info : MediaDiagnosticLevel.Warning);
    }

    // FatzAudio's event thread. A notice that arrives after headphones were opened again is old news.
    void OnCueLost(Fa.DjMixer mixer)
    {
        try
        {
            if (mixer.IsCueOpen)
                return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        OnLost(_cue);
    }

    // FatzAudio's event thread.
    void OnLost(OutputSlot slot)
    {
        // A notice that arrives after the room was opened again is old news. (No mixer yet: it is being made.)
        try
        {
            if (ReferenceEquals(slot, _master) && Mixer is { } mixer && mixer.Output.IsStarted)
                return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        AudioMixerDeviceEventArgs lost;
        lock (_state)
        {
            // Headphones the application closed meanwhile are nobody's loss.
            if (_disposed || (ReferenceEquals(slot, _cue) && !slot.IsChosen))
                return;

            slot.Problem = ReferenceEquals(slot, _master)
                ? $"{slot.Name ?? "The output device"} went away: the room is silent until it is opened again."
                : $"The headphones {slot.Name} went away; the room plays on.";
            slot.Waiting = true;
            slot.Losses++;
            slot.ForgetFailures();
            lost = slot.Event(AudioMixerDeviceChange.Lost, slot.Problem);
        }

        StartWatch();
        Report(lost, MediaDiagnosticLevel.Warning);
    }

    void StartWatch()
    {
        lock (_state)
        {
            if (!_disposed)
                _watch ??= new Timer(_ => Look(), null, _watchInterval, _watchInterval);
        }
    }

    /// <summary>
    /// One look at the device list while an output waits for its device (FatzAudio has no notice of a device that
    /// arrives, as for the player's own watch). Stops itself when nothing waits.
    /// </summary>
    void Look()
    {
        // An output that is busy with a device is left to the next look; the other one is not kept waiting.
        var looksAtMaster = _outputGate.TryEnter();
        var looksAtCue = _cueGate.TryEnter();
        IReadOnlyList<Fa.AudioDeviceInfo> devices;
        int masterLosses, cueLosses;
        try
        {
            lock (_state)
            {
                if (_disposed || !(looksAtMaster || looksAtCue))
                    return;

                (masterLosses, cueLosses) = (_master.Losses, _cue.Losses);
            }

            devices = ReadDevices();
        }
        finally
        {
            if (looksAtCue)
                _cueGate.Exit();
            if (looksAtMaster)
                _outputGate.Exit();
        }

        List<AudioMixerDeviceEventArgs> returned = [];
        Timer? done = null;
        lock (_state)
        {
            foreach (var slot in new[] { _master, _cue })
            {
                if (!(ReferenceEquals(slot, _master) ? looksAtMaster : looksAtCue))
                    continue;

                // A list read before the output was lost can't say that its device is back.
                if (!slot.Waiting || slot.Losses != (ReferenceEquals(slot, _master) ? masterLosses : cueLosses))
                    continue;

                var device = slot.Id is { Length: > 0 } id ? devices.FirstOrDefault(listed => listed.Id == id) : Resolve(devices, slot.Wanted);
                if (device is null)
                {
                    slot.ForgetFailures(); // it left: its return is news at once
                    continue;
                }

                if (Environment.TickCount64 < slot.NotBefore)
                    continue;

                slot.Choose(device);
                slot.Waiting = false;
                returned.Add(slot.Event(AudioMixerDeviceChange.Returned, $"{device.Name} is there and can be opened."));
            }

            if (!_master.Waiting && !_cue.Waiting)
                (done, _watch) = (_watch, null);
        }

        done?.Dispose();
        foreach (var args in returned)
            Report(args, MediaDiagnosticLevel.Info);
    }

    IReadOnlyList<Fa.AudioDeviceInfo> ReadDevices()
    {
        try
        {
            return _listDevices();
        }
        catch (Fa.AudioException ex)
        {
            DiagnosticRouter.Raise(MediaDiagnosticLevel.Warning, Category, $"The device list could not be read: {ex.Message}", innerException: ex);
            return [];
        }
    }

    void Report(AudioMixerDeviceEventArgs args, MediaDiagnosticLevel level)
    {
        DiagnosticRouter.Raise(level, Category, args.Message);
        Post(args);
    }

    void Post(AudioMixerDeviceEventArgs args) => _ = _events.Post(() =>
    {
        EventHandler<AudioMixerDeviceEventArgs>? handlers;
        lock (_state)
            handlers = _deviceChanged;
        HostEventDispatcher.Raise(this, handlers, args, nameof(DeviceChanged));
    });

    T Read<T>(Func<FatzAudioMixerHost, T> read)
    {
        lock (_state)
            return read(this);
    }

    void ThrowIfDisposed()
    {
        lock (_state)
            ObjectDisposedException.ThrowIf(_disposed, this);
    }

    /// <summary>The device a choice names now; the system default for none.</summary>
    static Fa.AudioDeviceInfo? Resolve(IReadOnlyList<Fa.AudioDeviceInfo> devices, string? idOrName) =>
        string.IsNullOrWhiteSpace(idOrName)
            ? devices.FirstOrDefault(static device => device.IsDefault)
            : FatzAudioDevices.Find(devices, idOrName);

    static string NotFound(string what, string? idOrName) =>
        string.IsNullOrWhiteSpace(idOrName) ? $"{what} could not be chosen: the system has no default output." : $"{what} '{idOrName}' was not found.";

    static string SameDevice(string name) =>
        $"The headphones and the room's output are the same device ({name}): choose another device for one of them.";

    static string WontOpen(string name, Exception ex) => $"{name} could not be opened: {ex.Message}";

    /// <summary>The device chosen for one output, and how it is. Guarded by the host's state lock.</summary>
    sealed class OutputSlot(AudioMixerOutput output)
    {
        /// <summary>What was asked for (id or name), until a device was found for it.</summary>
        public string? Wanted { get; set; }

        public string? Id { get; private set; }

        public string? Name { get; private set; }

        /// <summary>The device being opened, which the other output can't have either; null when none is.</summary>
        public string? OpeningId { get; set; }

        /// <summary>Why the output is not open; null when it is.</summary>
        public string? Problem { get; set; }

        /// <summary>The device list is being watched for the device.</summary>
        public bool Waiting { get; set; }

        /// <summary>The headphones were given to FatzAudio (open or lost), so it keeps the room off their device.</summary>
        public bool IsOnDevice { get; set; }

        /// <summary>Whether there is a device to open, or to look for.</summary>
        public bool IsChosen => Id is not null || !string.IsNullOrWhiteSpace(Wanted);

        /// <summary>How often the output was lost, so a look at the list can tell that it is older than a loss.</summary>
        public int Losses { get; set; }

        /// <summary>Before this <see cref="Environment.TickCount64"/> the device is not announced as returned.</summary>
        public long NotBefore { get; private set; }

        int _failures;

        /// <summary>
        /// Waits for a device that would not open. It may well be in the list still, so it is announced again only after
        /// a pause that doubles with each failure (up to 64 looks): a handler that reopens must not be called in a loop.
        /// </summary>
        public void WaitAfterFailure(TimeSpan interval)
        {
            Waiting = true;
            _failures = Math.Min(_failures + 1, 6);
            NotBefore = Environment.TickCount64 + (long)(interval.TotalMilliseconds * (1 << _failures));
        }

        public void ForgetFailures() => (_failures, NotBefore) = (0, 0);

        public void Choose(Fa.AudioDeviceInfo device) => (Id, Name) = (device.Id, device.Name);

        /// <summary>No device is chosen any more, and none is waited for.</summary>
        public void Forget()
        {
            (Wanted, Id, Name) = (null, null, null);
            (Waiting, IsOnDevice) = (false, false);
            ForgetFailures();
        }

        public AudioMixerDeviceEventArgs Event(AudioMixerDeviceChange change, string message) => new(output, change, Id, Name, message);
    }
}
