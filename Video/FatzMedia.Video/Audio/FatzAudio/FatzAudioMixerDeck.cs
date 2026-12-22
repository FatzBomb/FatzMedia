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
/// and vocal removal stay with the song. <c>AudioOutputDeviceId</c>, <c>AudioOutputFallbackMode</c> and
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
/// plays at a time. Disposing it leaves the deck empty with its fader up.
/// </summary>
sealed class MixerDeckLease : IDisposable
{
    readonly FatzAudioMixerHost _host;
    readonly Fa.DjMixer _mixer;
    // Guards what is on the deck: the player's engines may load it from different threads.
    readonly Lock _loadGate = new();
    int _disposed;
    volatile bool _mixerClosed;

    internal MixerDeckLease(FatzAudioMixerHost host, Fa.AudioEngine engine, Fa.DjMixer mixer, int index, NormalizationOptions normalization)
    {
        _host = host;
        _mixer = mixer;
        Engine = engine;
        Index = index;
        Normalization = normalization;
        Deck = mixer.Decks[index];
        Deck.Gain = 1;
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
    /// <exception cref="ObjectDisposedException">The mixer was disposed.</exception>
    public void Load(Fa.AudioStream stream)
    {
        lock (_loadGate)
            Deck.Load(stream, force: true);
    }

    /// <summary>The player's volume: the deck's fader.</summary>
    public void SetVolume(float volume, TimeSpan ramp)
    {
        if (ramp > TimeSpan.Zero)
            Deck.Ramp(Fa.DeckParameter.Gain, volume, ramp);
        else
            Deck.Gain = volume;
    }

    public void SetNormalize(bool on) => _host.SetNormalize(this, on);

    internal void OnMixerClosed()
    {
        _mixerClosed = true;
        MixerClosed?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            lock (_loadGate)
                Deck.Unload(force: true);
            Deck.Gain = 1;
        }
        catch (Exception ex) when (ex is Fa.AudioException or ObjectDisposedException)
        {
            // The mixer went first and emptied its decks.
        }

        _host.Release(this);
    }
}
