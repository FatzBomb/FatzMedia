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

The player's fades run in the mixer too, exact to the sample and free of the application's timers. They belong to the song,
so a fade waits while the song is paused or its output is lost, and goes on with it; stopping or loading a song ends it.
A fade in can be asked for before `Play`: the song is silent until then, and the fade begins with it. Its task is not over
before that, so don't await it first. Cancelled before `Play`, the song stays silent, as any cancelled fade stays where it
is, until a stop, a load or another fade:

```csharp
Task<bool> fadeIn = right.FadeInAsync(TimeSpan.FromSeconds(3));
await right.PlayAsync();
```

## Listening in the headphones

<xref:FatzMedia.Video.Audio.FatzAudioMixerDeck.TrySetRoute*> says where a deck is heard. The song isn't touched by it: it
plays on, or stays stopped, where it is.

| `AudioMixerDeckRoute` | Room | Headphones |
|---|---|---|
| `Room` (default) | at the player's volume | no |
| `RoomAndCue` | at the player's volume | yes |
| `CueOnly` | no, whatever volume is set and whatever is loaded | yes |

```csharp
// Listen to the song on the idle deck while the room hears the other one.
mixer.CueVolume = 0.7;                                          // the headphones' own volume
if (!mixer.Decks[1].TrySetRoute(AudioMixerDeckRoute.CueOnly, out string? problem))
{
    ShowWarning(problem);                                       // nothing changed: don't play it
    return;
}

await right.PlayAsync();

// Later, live from the same place: at once...
mixer.Decks[1].TrySetRoute(AudioMixerDeckRoute.Room, out _);

// ...or up from silence, and then off the headphones.
await mixer.Decks[1].FadeVolumeAsync(1, TimeSpan.FromSeconds(4), AudioVolumeCurve.EqualPower);
mixer.Decks[1].TrySetRoute(AudioMixerDeckRoute.Room, out _);
```

- Choose `CueOnly` before `Play`. On a song that plays, the room hears it for another 5 ms.
- `Room` puts the fader at the player's volume. If `FadeVolumeAsync` had moved it, it goes where that left it (also 0) until
  the volume is set or a song is loaded.
- The headphones hear a deck before its fader: with the song's fades, tempo and key, at `CueVolume`, without the player's
  volume. Their meter is `TryGetCueLevels`; the deck's own reads silence in `CueOnly`.
- The headphones only ever hear decks that were sent there, never the room's mix.
- Without headphones, or while the room's output is lost, `CueOnly` and `RoomAndCue` are refused with the reason. `Room`
  always works.
- When the headphones go away, a deck in `CueOnly` stays out of the room; its song goes on unheard, and is heard again after
  `TryReopenCue`. When the room's output goes away the headphones fall silent with it, because they run on its clock, and all
  songs wait for `TryReopenOutput`.
- Disposing or resetting the player puts its deck back to `Room`. Loading another song doesn't.

## Levels

Read the levels when the meter draws, for instance from a UI timer. A read allocates nothing and never waits for a device
that is being opened.

```csharp
void OnMeterTick(object? sender, EventArgs e)
{
    if (mixer.Decks[0].TryGetLevels(out AudioOutputLevels deck))
        leftMeter.Show(deck.PeakLeft, deck.PeakRight, deck.RmsLeft, deck.RmsRight);
    if (mixer.TryGetMasterLevels(out AudioOutputLevels room))
        roomMeter.Show(room.PeakLeft, room.PeakRight, room.RmsLeft, room.RmsRight);
}
```

| Meter | Where |
|---|---|
| `FatzAudioMixerDeck.TryGetLevels` | One deck after normalization, fades and its fader; before `MasterVolume` and the limiter. The same as the player's `TryGetAudioOutputLevels`, and also there between players. |
| `FatzAudioMixerHost.TryGetMasterLevels` | What the room hears: both decks after `MasterVolume` and the limiter. |
| `FatzAudioMixerHost.TryGetCueLevels` | What the headphones hear: the decks sent there, after `CueVolume`. |

Peak and RMS are over the last 50 ms, 1 is full scale, and silence is exactly 0. The first read starts the measuring, so it
is silent. Losing the headphones silences their meter and changes no other.

## Volume moves

<xref:FatzMedia.Video.Audio.FatzAudioMixerDeck.FadeVolumeAsync*> moves a deck's fader and
<xref:FatzMedia.Video.Audio.FatzAudioMixerHost.FadeMasterVolumeAsync*> the volume of the room, over a time and with a curve
(`Linear`, `EqualPower`, `Logarithmic`, `SCurve`). The mixer runs the move, so a busy application doesn't disturb it.

```csharp
// Change over from the left deck to the right one, then stop the left.
Task<bool> down = mixer.Decks[0].FadeVolumeAsync(0, TimeSpan.FromSeconds(5), AudioVolumeCurve.EqualPower);
_ = mixer.Decks[1].FadeVolumeAsync(1, TimeSpan.FromSeconds(5), AudioVolumeCurve.EqualPower);
if (await down)
    await left.StopAsync();

// The room down over three seconds, unless the user calls it off.
bool quiet = await mixer.FadeMasterVolumeAsync(0, TimeSpan.FromSeconds(3), cancellationToken: token);
```

- The task gives true at the target. It gives false, and doesn't throw, when the move was cancelled (the volume stays where
  it is) or something took over: another move, which goes on from there without a click, a volume that was set, or a
  dispose.
- A deck's move goes on through a pause and with no song on the deck. While the room's output is lost it stands still, and
  goes on after `TryReopenOutput`. Losing the headphones doesn't touch it.
- The player doesn't see a deck's move: its `Effects.Volume` stays as it was. Setting that volume or loading the next song puts
  the fader back to it and ends a move, so no song starts on a deck that was left silent. (In `CueOnly` it stays silent in
  the room; a move up from there opens it.)
- To fade a song and leave the volume alone, use the player's `FadeOutAsync` and `FadeInAsync`.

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

`null` is no headphones, also in the options: `TrySetCueDevice(null, out _)` closes them without an event, and their device is
free for the room. `CueProblem` then says that none are chosen; `TrySetCueDevice` with a device brings them back.

When a device goes away its output is silent and the songs stand still on their decks (without headphones, the room plays
on). Nothing plays anywhere else, and nothing comes back by itself. `DeviceChanged` says when the device was lost and
when the same one is there again; one call then plays on from the same place:

```csharp
mixer.DeviceChanged += (sender, e) =>             // a background thread; calling the mixer from here is fine
{
    Log(e.Message);
    if (e.Change != AudioMixerDeviceChange.Returned)
        return;

    if (e.Output == AudioMixerOutput.Master)
        _ = mixer.TryReopenOutput(out _);
    else
        _ = Task.Run(() => mixer.TryReopenCue(out _));   // may take seconds: the next event must not wait for it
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
move one output to another device and leave the other alone. Headphones on outputs 3 and 4 or on a split cable are on the
room's device: they are lost and come back with it, told by the event for `Master`. When the room moves to a device without outputs
3 and 4, or back to one with them, there is an event for `Cue` too. Without a system notice for a device that arrives, the mixer
looks at the device list once a second, only while it waits for one.

### Which calls can wait

A device can take seconds to open, Bluetooth headphones most of all. Make these calls on a background thread, not on the UI's:

| Call | Waits for |
|---|---|
| `TrySetCueDevice`, `TryReopenCue` | the headphones to open or close, and an earlier call of these two |
| `TrySetOutputDevice`, `TryReopenOutput` | the room's output to open, and an earlier call of these two; never for the headphones |
| `Dispose` | whatever is opening; the room is silent at once unless its own output is |

Nothing else waits, in either case: volumes, fades, `TrySetRoute`, `CueVolume`, the levels, and playing, seeking, stopping
and loading on the decks. While other headphones open, the ones before play on, and they stay when the new ones won't open. A
handler of `DeviceChanged` keeps the next event waiting, so don't reopen headphones inside it.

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

## Automated tests

<xref:FatzMedia.Video.Audio.SimulatedAudioDevices> stands in for the system's devices, for tests only: the mixer plays in real
time, makes no sound and touches no device, and the devices can be unplugged.

```csharp
var devices = new SimulatedAudioDevices("Speakers", "Headphones");       // ids "01" and "02"; the first is the default
using var mixer = new FatzAudioMixerHost(new FatzAudioMixerOptions
{
    SimulatedDevices = devices,
    CueMode = AudioMixerCueMode.SecondDevice,
    CueDeviceId = "02",
});
devices.Disconnect("Speakers");       // DeviceChanged: Master, Lost
devices.Connect("Speakers");          // Master, Returned; then TryReopenOutput
```

## Lifetime

Dispose the players first, then the mixer. If the mixer goes first, the players on it stop, `Play` is refused from then on
(create new players), and disposing them later is safe.
