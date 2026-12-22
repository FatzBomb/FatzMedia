using System.Diagnostics.CodeAnalysis;
using FatzMedia.Video.Core.Abstractions;
using FatzMedia.Video.Core.Configuration;
using Fa = global::FatzMedia.Audio;

namespace FatzMedia.Video.Audio;

/// <summary>
/// A deck of a <see cref="FatzAudioMixerHost"/>. A player whose
/// <see cref="MediaPlayerConfiguration.AudioEngineFactory"/> is a deck plays all its sound there instead of opening an
/// output of its own. One player at a time; disposing the player frees the deck.
/// </summary>
/// <remarks>
/// The player's volume is the deck's fader and its balance the pan of the song on it; fades, tempo, key, equalizer, MPX
/// and vocal removal stay with the song. <see cref="FadeVolumeAsync"/> moves the fader itself. <c>AudioOutputDeviceId</c>, <c>AudioOutputFallbackMode</c> and
/// <c>Normalization</c> of the player's configuration have no effect: the mixer has its own.
/// </remarks>
/// <example>
/// <code>
/// var left = await Player.CreateAsync(new MediaPlayerConfiguration { AudioEngineFactory = mixer.Decks[0] }, nativePaths, platform);
/// </code>
/// </example>
public sealed class FatzAudioMixerDeck : IAudioEngineFactory
{
    readonly FatzAudioMixerHost _host;

    internal FatzAudioMixerDeck(FatzAudioMixerHost host, int index)
    {
        _host = host;
        Index = index;
    }

    /// <summary>Gets the deck's place in <see cref="FatzAudioMixerHost.Decks"/>, from 0.</summary>
    public int Index { get; }

    /// <inheritdoc />
    public string Name => $"FatzAudio mixer deck {Index + 1}";

    /// <summary>Gets whether a player has the deck.</summary>
    public bool IsInUse => _host.IsTaken(Index);

    /// <summary>
    /// Gets where the deck's fader is, 0 to 1: the player's volume, unless <see cref="FadeVolumeAsync"/> moved it. Follows a
    /// running move. 0 while the deck is in the headphones only (<see cref="AudioMixerDeckRoute.CueOnly"/>).
    /// </summary>
    public double Volume => _host.Fader(Index).Volume;

    /// <summary>
    /// Gets where the deck is heard; <see cref="AudioMixerDeckRoute.Room"/> until <see cref="TrySetRoute"/>, and again after the
    /// player on it is disposed or reset. It stays the same when a device is lost: a deck in the headphones only never opens to
    /// the room by itself.
    /// </summary>
    public AudioMixerDeckRoute Route => _host.GetRoute(Index);

    /// <summary>
    /// Sends the deck to the room, to the headphones, or to both. The song plays on, or stays stopped, where it is.
    /// </summary>
    /// <remarks>
    /// <para><see cref="AudioMixerDeckRoute.CueOnly"/> is for listening to a song before the room hears it. Choose it before
    /// <c>Play</c>, with or without a song on the deck: from then on nothing of the deck reaches the room, also when the player's
    /// volume is set or another song is loaded. The headphones hear it before the fader: at
    /// <see cref="FatzAudioMixerHost.CueVolume"/>, with the player's fades, tempo and key, but not its volume.</para>
    /// <para>To let the room hear it from the same place, choose <see cref="AudioMixerDeckRoute.Room"/>: the fader goes to the
    /// player's volume at once, without a click. (After a <see cref="FadeVolumeAsync"/> it goes where that left it, also to 0,
    /// until the volume is set or a song is loaded.) Or call <see cref="FadeVolumeAsync"/>, which brings it up from silence; the
    /// deck then stays in the headphones too until <see cref="AudioMixerDeckRoute.Room"/> is chosen.</para>
    /// </remarks>
    /// <param name="route">Where the deck is to be heard.</param>
    /// <param name="problem">Why it can't be heard in the headphones, as a sentence to show; <see langword="null"/> on success.
    /// The deck then stays where it was, so don't start a song that only the headphones should hear.</param>
    /// <returns>Whether the deck is heard there. Always true for <see cref="AudioMixerDeckRoute.Room"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">An unknown <paramref name="route"/>.</exception>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    /// <example>
    /// <code>
    /// if (mixer.Decks[1].TrySetRoute(AudioMixerDeckRoute.CueOnly, out string? problem))
    ///     await right.PlayAsync();                                  // in the headphones only
    /// else
    ///     ShowWarning(problem);
    /// // ...
    /// mixer.Decks[1].TrySetRoute(AudioMixerDeckRoute.Room, out _);  // now the room hears it, from the same place
    /// </code>
    /// </example>
    public bool TrySetRoute(AudioMixerDeckRoute route, [NotNullWhen(false)] out string? problem) => _host.TrySetRoute(Index, route, out problem);

    /// <summary>
    /// Reads the deck's live levels for a level meter: after normalization, fades and the fader, before the master volume and
    /// the limiter, without the other deck. The same as the <see cref="PlayerCore.TryGetAudioOutputLevels"/> of the player on
    /// it, also between players. Cheap enough for every frame of the user interface: it allocates nothing and does not wait
    /// while the mixer opens a device.
    /// </summary>
    /// <param name="levels">The levels; silence when nothing plays, or on false.</param>
    /// <returns>False only after the mixer was disposed. The first read starts measuring, so it reads silence.</returns>
    /// <example>
    /// <code>
    /// if (mixer.Decks[0].TryGetLevels(out AudioOutputLevels levels))   // from a UI timer
    ///     leftMeter.Show(levels.PeakLeft, levels.PeakRight);
    /// </code>
    /// </example>
    public bool TryGetLevels(out AudioOutputLevels levels) => _host.TryGetDeckLevels(Index, out levels);

    /// <summary>
    /// Moves the deck's fader to a volume over a time and completes when it is over. The mixer runs the move, exact to the
    /// sample, however busy the application is; a pause, or no song on the deck, does not hold it up. It starts from where the
    /// fader is, also in the middle of another move, without a click.
    /// </summary>
    /// <remarks>
    /// <para>It moves the player's volume without the player knowing: <see cref="Controllers.MediaEffects.Volume"/> stays as it
    /// was. The next song that is loaded, or a new value of that volume, puts the fader back and ends a move that still runs, so
    /// a deck is never left silent for the next song. To fade a song and keep the volume, use
    /// <see cref="PlayerCore.FadeOutAsync"/> and <see cref="PlayerCore.FadeInAsync"/>.</para>
    /// <para>A deck in the headphones only (<see cref="AudioMixerDeckRoute.CueOnly"/>) opens to the room with it and moves up
    /// from silence; its route is then <see cref="AudioMixerDeckRoute.RoomAndCue"/>. A move to 0 leaves it closed.</para>
    /// <para>While the room's output is lost the move stands still with the songs, and goes on once it is opened again.</para>
    /// </remarks>
    /// <param name="volume">The volume to move to, 0 to 1.</param>
    /// <param name="duration">How long it takes; zero sets the volume at once.</param>
    /// <param name="curve">The shape of the move.</param>
    /// <param name="cancellationToken">Stops the move: the fader stays where it is.</param>
    /// <returns>True when the fader got there; false when the move was cancelled, or ended by another move, the player's volume,
    /// a new song, or the player or the mixer being disposed.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is negative, or an unknown <paramref name="curve"/>.</exception>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    /// <example>
    /// <code>
    /// Task&lt;bool&gt; down = mixer.Decks[0].FadeVolumeAsync(0, TimeSpan.FromSeconds(5), AudioVolumeCurve.EqualPower);
    /// Task&lt;bool&gt; up = mixer.Decks[1].FadeVolumeAsync(1, TimeSpan.FromSeconds(5), AudioVolumeCurve.EqualPower);
    /// if (await down)
    ///     await left.StopAsync();
    /// </code>
    /// </example>
    public Task<bool> FadeVolumeAsync(double volume, TimeSpan duration, AudioVolumeCurve curve = AudioVolumeCurve.Linear, CancellationToken cancellationToken = default) =>
        _host.FadeAsync(_host.Fader(Index), volume, duration, curve, cancellationToken);

    /// <summary>Called by the player that is created with this deck; not for application code.</summary>
    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// Another player has the deck. (A player created with it then starts without sound and says why in
    /// <see cref="PlayerCore.AudioEngineProblem"/>.)
    /// </exception>
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    public IAudioEngine Create(MediaPlayerConfiguration configuration)
    {
        var lease = _host.Take(Index);
        try
        {
            return new FatzAudioEngine(configuration, deck: lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }
}

/// <summary>
/// One player's hold on a deck, shared by its file engine and its push outputs (video audio, soundtracks), of which one
/// plays at a time. Disposing it leaves the deck empty with its fader up, heard in the room only.
/// </summary>
sealed class MixerDeckLease : IDisposable
{
    readonly FatzAudioMixerHost _host;
    readonly Fa.DjMixer _mixer;
    // Guards the deck: the player's engines may load it and set its volume from different threads, and what comes from them
    // after Dispose must not reach the next player's song.
    readonly Lock _deckGate = new();
    readonly MixerFader _fader;
    bool _disposed;
    volatile bool _mixerClosed;

    internal MixerDeckLease(FatzAudioMixerHost host, Fa.AudioEngine engine, Fa.DjMixer mixer, MixerFader fader, int index, NormalizationOptions normalization)
    {
        _host = host;
        _mixer = mixer;
        _fader = fader;
        Engine = engine;
        Index = index;
        Normalization = normalization;
        Deck = mixer.Decks[index];
        _fader.Set(1);
    }

    /// <summary>Raised once when the mixer is disposed while the player still has the deck, before the sound stops.</summary>
    public event Action? MixerClosed;

    /// <summary>Whether <see cref="MixerClosed"/> was raised, for a subscriber that came too late for it.</summary>
    public bool IsMixerClosed => _mixerClosed;

    public Fa.AudioEngine Engine { get; }

    public Fa.DjDeck Deck { get; }

    public Fa.OutputDevice Output => _mixer.Output;

    public int Index { get; }

    public NormalizationOptions Normalization { get; }

    /// <summary>The player's normalization switch (see <see cref="FatzAudioMixerHost"/>). Guarded by the host.</summary>
    internal bool Normalize { get; set; } = true;

    /// <summary>Puts a stream on the deck, in place of the one there; nothing when it is on it already.</summary>
    /// <exception cref="ObjectDisposedException">The player gave the deck back, or the mixer was disposed.</exception>
    public void Load(Fa.AudioStream stream)
    {
        lock (_deckGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Deck.Load(stream, force: true);
        }
    }

    /// <summary>The player's volume: the deck's fader. Nothing once the player gave the deck back.</summary>
    public void SetVolume(float volume, TimeSpan ramp)
    {
        lock (_deckGate)
        {
            if (!_disposed)
                _fader.Set(volume, ramp);
        }
    }

    public void SetNormalize(bool on) => _host.SetNormalize(this, on);

    internal void OnMixerClosed()
    {
        _mixerClosed = true;
        MixerClosed?.Invoke();
    }

    public void Dispose()
    {
        lock (_deckGate)
        {
            if (_disposed)
                return;

            _disposed = true;
            try
            {
                Deck.Unload(force: true);
                _fader.Set(1);
                _host.ResetRoute(Index);
            }
            catch (Exception ex) when (ex is Fa.AudioException or ObjectDisposedException)
            {
                // The mixer went first and emptied its decks.
            }
        }

        _host.Release(this);
    }
}
