# Audio output devices

The player plays on one output device, chosen when the player is created. By default that is the system default device, and the player follows it when the system changes it. Players can also share one output, with headphones beside it: see [Players on a shared mixer](mixer-host.md). This article covers listing the devices, selecting one, what happens when the default device is rerouted or a device disappears, and what your application can do about it.

## Listing devices

<xref:FatzMedia.Video.Audio.FatzAudioOutputDevices> lists the usable output devices. The first entry is always the synthetic "Primary (device default)" entry. It needs the FatzAudio native library.

```csharp
foreach (AudioOutputDeviceInfo device in FatzAudioOutputDevices.Enumerate())
    Console.WriteLine($"{device.Id ?? "(default)"}: {device.DisplayName} (primary: {device.IsPrimary})");
```

Each <xref:FatzMedia.Video.AudioOutputDeviceInfo> has an `Id` (`null` for the default entry), a `Name` and `IsPrimary`. `DisplayName` is the text for a selector.

## Selecting a device

The device is part of the player's configuration:

```csharp
var configuration = new MediaPlayerConfiguration
{
    AudioOutputDeviceId = device.Id,
    AudioOutputFallbackMode = AudioOutputFallbackMode.NoFallback,
};
```

| Setting | Values | Default |
|---|---|---|
| `AudioOutputDeviceId` | `null` for the system default, or a device id (or the exact device name, case ignored) from `Enumerate()` | `null` |
| `AudioOutputFallbackMode` | `FallbackToPrimary`: use the default device if the chosen one cannot be opened or goes away. `NoFallback`: never play on another device, at creation or later. | `FallbackToPrimary` |

The device is chosen once, when the player starts. To change it later, call `Reset` with a new configuration:

```csharp
bool ok = player.Reset(newConfiguration, nativeLibraryPaths);
```

`Reset` blocks the calling thread and rebuilds the engine. No media is loaded afterwards: your application must reload the item and resume playback. Volume, pitch, tempo and the other runtime settings go back to their defaults (each change raises its event with `MediaChangeReason.PlayerReset`), while presentation surfaces stay attached. Call it from a worker thread, not from the UI thread.

If the chosen device cannot be opened and the mode is `FallbackToPrimary`, the engine raises a `Bootstrap` warning diagnostic and uses the default device. With `NoFallback`, an error diagnostic is raised, no audio output is available, and loads that need audio fail. A chosen device that goes away while playing moves to the default, unless the mode is `NoFallback` (below).

## Following the default device

With `AudioOutputDeviceId = null` (the default), the player follows the system. When the user changes the default playback device, FatzAudio moves the output with it and playback continues. The player does not stop, pause or reopen anything.

The player does tell you about it. FatzAudio's device watch raises `AudioDeviceChanged`:

```csharp
player.AudioDeviceChanged += (_, e) =>
    dispatcher.Post(() => statusText.Text = e.Kind switch
    {
        AudioDeviceChangeKind.DefaultDeviceChanged => $"Output is now {e.DeviceName}",
        AudioDeviceChangeKind.DeviceRemoved => "Audio output lost",
        AudioDeviceChangeKind.DeviceAdded => "A new audio device appeared",
        _ => e.FailureMessage ?? e.Kind.ToString(),
    });
```

The event is fed by an <xref:FatzMedia.Video.Core.Abstractions.IAudioDeviceMonitor> that the player starts for modes that use audio output. The monitor reports each change as an <xref:FatzMedia.Video.Core.Abstractions.AudioDeviceChangeInfo>, which `AudioDeviceChangedEventArgs` wraps as `Info`.

<xref:FatzMedia.Video.AudioDeviceChangedEventArgs> carries:

| Member | Meaning |
|---|---|
| `Kind` | `DefaultDeviceChanged`, `DeviceStateChanged`, `DeviceRemoved`, `DeviceAdded` or `Unrecoverable`. |
| `DeviceName` | Friendly name of the affected endpoint, when known. |
| `DeviceId` | Device id, when known. |
| `FailureMessage` | Human-readable text. For a default-device change it describes the change; it is not an error. |
| `HResult` | Platform error code, or 0 when there is none. |

What the kinds mean in practice:

- **`DefaultDeviceChanged`:** the system default output changed. Playback follows when the player uses the default. A player pinned to an explicit device keeps using that device.
- **`DeviceAdded`:** a playback device appeared.
- **`DeviceRemoved`:** the device the player plays on went away. FatzAudio moves the output to the default device. A different device going away is a `DeviceStateChanged`.
- **`DeviceStateChanged`:** another change to the device list or to a device.

## When a chosen device is unplugged and comes back

A player created with an `AudioOutputDeviceId` (and the default `FallbackToPrimary`) moves its sound to the default device as soon as that device goes away
(within about a second), and back to it when it returns, however much later: a USB interface pulled out by mistake
and plugged in again carries on where the show is. If the user changes the system default while the device is away
(more than 3 seconds after it went away, so not Windows replacing a lost default), the player takes that as their
choice and stops waiting. Each step is logged at Info (category `FatzAudioEngine`): "went away: playing on the
default device until it returns", "Back on <name>", or "no longer waiting for it".

## No fallback: a headphone preview that the room must never hear

With `AudioOutputFallbackMode.NoFallback` the sound stays on the chosen device for the player's whole life. When that
device goes away while the player lives (unplugged, disabled, or the system moves the output, as Android and iOS do),
FatzAudio silences the output at once and closes and stops it; nothing is ever played on the default, not even for a
moment. The player then:

- stops the song (the state goes to `Stopped`),
- raises `AudioDeviceChanged` with `Kind` `Unrecoverable`, the device's id and name, and a `FailureMessage`,
- refuses to play from then on, even when the device comes back. Create a new player (or call `Reset`) to play again.

Two platform limits. On Android the only listed device has an empty id: it is the system default under another name,
so a `NoFallback` player on it opens and behaves as before (it follows the system). On iOS every route change closes a
`NoFallback` output, even one that keeps the same output (a category change, waking from sleep), because the system's
notice does not say why the route changed. Neither has been tried on a device yet.

```csharp
var cue = await Player.CreateAsync(new MediaPlayerConfiguration
{
    Mode = MediaPlayerMode.Audio,
    AudioOutputDeviceId = headphones.Id,
    AudioOutputFallbackMode = AudioOutputFallbackMode.NoFallback,
}, nativePaths, platform);
cue.AudioDeviceChanged += (_, e) =>
{
    if (e.Kind == AudioDeviceChangeKind.Unrecoverable)
        dispatcher.Post(() => ShowCueLost(e.FailureMessage));   // already silent and stopped
};
```

The core never changes the transport state because of these events; the audio engine moves the output itself (with
`NoFallback`, it stops it). The same information is also logged as `MediaDiagnostic` warnings (categories `AudioDeviceMonitor` and `AudioOutput`).

The event fires on a background thread. Marshal to the UI thread before you touch controls.

## Level meter

`TryGetAudioOutputLevels` reads what the player's output device plays now, for a level (VU) meter. It covers everything
the player sends to its device: audio files, archive entries (karaoke ZIPs), MIDI and KAR, CD+G songs, and the sound of
videos and soundtracks. The levels are measured after the volume, fades, normalization and the limiter, so a muted or
paused player reads silence.

```csharp
// A 30 Hz UI timer; nothing is allocated per call and no load is waited for.
timer.Tick += (_, _) =>
{
    player.TryGetAudioOutputLevels(out AudioOutputLevels levels);
    meter.Value = Math.Min(levels.Peak, 1);   // the louder channel; PeakLeft/PeakRight, RmsLeft/RmsRight per channel
};
```

<xref:FatzMedia.Video.AudioOutputLevels> holds the peak and RMS of each channel over the last 50 ms (linear, 1 = full
scale; a hot source can read a little above 1 while the limiter is off, without normalization), plus `Peak`, `Rms` and
`IsSilent`. The method returns `false` with silence when there is nothing to measure: a `Background`-mode player, an
audio engine that did not start or is your own `IAudioEngineFactory`'s, during `Reset` or a mode switch, and after
`Dispose`. The first read starts the measurement, so it reads silence. A web page played by the WebView2 player is not
measured.

## Things to watch

- A `Background`-mode player opens no audio device and raises no device events. See [Player modes](../playback/player-modes.md).
- Device ids can change between runs and after a device is plugged in. Store the device name and match it again at startup; `AudioOutputDeviceId` accepts a name.
- `MediaErrorCode.AudioDeviceLost` exists in the error codes but the engine does not raise it today. Use `AudioDeviceChanged`.
- The same device events and device list work on Windows and Linux. On Linux, FatzAudio's null output device (used by the native tests) needs no sound server.
- If the picture drifts against the sound on a Bluetooth or USB output, use the [sync offsets](sync-offsets.md).
