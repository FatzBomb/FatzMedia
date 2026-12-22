# Players on a shared mixer

By default every player has an output of its own. An application with two decks can instead make one mixer,
<xref:FatzMedia.Video.Audio.FatzAudioMixerHost>, and give each player a deck of it: one output for the room, headphones
beside it, one limiter over the whole mix. Players without a deck work exactly as before, also beside a mixer.

```csharp
using FatzMedia.Video.Audio;

using var mixer = new FatzAudioMixerHost(new FatzAudioMixerOptions
{
    OutputDeviceId = speakers.Id,                 // null: the system default device
    CueMode = AudioMixerCueMode.SecondDevice,     // None, Channels34, SplitCable, SecondDevice
    CueDeviceId = headphones.Id,
    LatencyMode = AudioMixerLatencyMode.Low,
});

Player left = await Player.CreateAsync(
    new MediaPlayerConfiguration { AudioEngineFactory = mixer.Decks[0] }, nativePaths, platform);
Player right = await Player.CreateAsync(
    new MediaPlayerConfiguration { AudioEngineFactory = mixer.Decks[1] }, nativePaths, platform);
```

The deck gets all the player's sound: audio files, karaoke ZIPs, CD+G songs, MIDI and KAR, the sound of videos and
soundtracks. The picture follows the deck's clock. Loading, playing, seeking, `Reset` and disposing are as for any
player. A web page's own sound is not on the deck.

A deck takes one player at a time. A second one starts without sound and says so in `PlayerCore.AudioEngineProblem`;
`FatzAudioMixerDeck.IsInUse` tells beforehand. Disposing the player frees the deck.

## The controls of a player on a deck

| Player | On the deck |
|---|---|
| Volume | The deck's fader. It stays where it is from song to song. |
| Balance | The song's pan, set again for each song. |
| Fades, crossfade envelopes | On the song, before the fader: the volume is unchanged after a fade. |
| Tempo, pitch, equalizer, MPX, vocal removal | On the song, as without a mixer. |
| `Normalize` | Per mixer: songs are normalized while no player on it has the switch off. |
| `TryGetAudioOutputLevels` | The deck: after normalization, fades and volume, before the master volume and the limiter, without the other deck. |
| `AudioOutputDeviceId`, `AudioOutputFallbackMode`, `Normalization` of the configuration | No effect: the mixer has its own. |
| `AudioDeviceChanged` | Not raised: listen to the mixer's `DeviceChanged`. |

A song is normalized once, and there is one limiter, on the whole mix after `MasterVolume`. It is always on, also with
normalization off. The loudness target, the ceiling and the cache folder are the mixer's
`FatzAudioMixerOptions.Normalization`.

## Devices: the sound stays where it was put

The mixer opens the device it is given and stays on it. `null` is the device that is the system default when the mixer
opens; `OutputDeviceId` then gives its real id, and a later change of the default moves nothing. A room device that is
missing or does not open is an `InvalidOperationException`.

Headphones never keep the room silent. When they are missing, or are the room's own device, the mixer opens without them:

```csharp
if (!mixer.IsCueAvailable)
    ShowWarning(mixer.CueProblem);                // "The headphones and the room's output are the same device (...)..."

if (!mixer.TrySetCueDevice(other.Id, out string? problem))   // when the user picks others
    ShowWarning(problem);
```

When a device goes away its output is silent and the songs stand still on their decks (without headphones, the room plays
on). Nothing plays anywhere else, and nothing comes back by itself. `DeviceChanged` says when the device was lost and
when the same one is there again; one call then plays on from the same place:

```csharp
mixer.DeviceChanged += (sender, e) =>             // a background thread; calling the mixer from here is fine
{
    Log(e.Message);
    if (e.Change == AudioMixerDeviceChange.Returned)
    {
        _ = e.Output == AudioMixerOutput.Master
            ? mixer.TryReopenOutput(out string? problem)
            : mixer.TryReopenCue(out problem);
    }
};
```

| `AudioMixerDeviceChange` | Meaning |
|---|---|
| `Lost` | The device went away. `IsOutputAvailable` / `IsCueAvailable` are false, `OutputProblem` / `CueProblem` say why. |
| `Returned` | The chosen device can be opened (again). Nothing was opened yet. |
| `Opened` | The output plays on its device, after a reopen or a move. |
| `Unavailable` | The mixer opened without its headphones. Told to the first handler that is added. |

`TryReopenOutput` and `TryReopenCue` can be called at any time, for instance from a button. They do nothing when the
output is open, and return false with a reason when the device is still away. `TrySetOutputDevice` and `TrySetCueDevice`
move one output to another device and leave the other alone. Without a system notice for a device that arrives, the mixer
looks at the device list once a second, only while it waits for one.

## Beat grids

An application that knows a song's tempo and beats gives them to the player after each load. A deck uses them for beat
sync, beat loops and beat-aligned mixes; <xref:FatzMedia.Video.PlayerCore.SetBeatGrid*> also works without a mixer.

```csharp
if (await left.LoadAsync(song.Path))
{
    _ = left.SetBeatGrid(new AudioBeatGrid
    {
        Bpm = song.Bpm,
        FirstBeat = song.FirstBeat,               // in the file, silence included
        TempoChanges = [new(song.FirstBeat, 120, 0), new(TimeSpan.FromSeconds(60.25), 124, 120)],   // only if it changes
    });
}
```

A song's musical key can't be given: FatzAudio has no setting for it.

## Lifetime

Dispose the players first, then the mixer. If the mixer goes first, the players on it stop, `Play` is refused from then on
(create new players), and disposing them later is safe.
