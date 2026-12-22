# Output devices

An `fa_device` is an opened playback device. Streams are attached to it and mixed into it. You always hold the device handle and pass it explicitly. There's no "current device" per thread.

## C

```c
fa_engine* engine;
fa_engine_create(NULL, &engine);

/* List playback devices */
uint32_t n = 0;
fa_device_count(engine, FA_DEVICE_PLAYBACK, &n);
for (uint32_t i = 0; i < n; i++) {
    fa_device_info di = { .struct_size = sizeof(di) };
    fa_device_get_info(engine, FA_DEVICE_PLAYBACK, i, &di);
    printf("%s%s\n", di.name, di.is_default ? " (default)" : "");
}

/* Open the system default (NULL), or a specific one by di.id */
fa_device* out;
fa_device_open(engine, NULL, &out);

fa_device_start(out);          /* idempotent: starting twice is fine */
int32_t running;
fa_device_is_started(out, &running);
fa_device_stop(out);           /* idempotent; attached streams keep their position */

fa_device_close(out);          /* detaches any streams still on it */
```

## C#

```csharp
using var engine = AudioEngine.Create();
foreach (var d in engine.OutputDevices)
    Console.WriteLine($"{d.Name}{(d.IsDefault ? " (default)" : "")}");

using var output = engine.OpenOutput();      // system default
output.Start();
Console.WriteLine(output.IsStarted);         // true
output.Stop();
```

## Cue output: previewing on a second device

A media player or karaoke host often previews the next song on headphones while the room hears the current one. Open a second device for the headphones and attach the preview stream to it. Each device has its own mix, volume, buses, limiter and levels, and the two never affect each other.

Open the cue device by its id from the device list, not with NULL, so it stays on the headphones whatever the system default is.

```c
fa_device *room, *cue;
fa_device_open(engine, NULL, &room);                    /* the main output */
fa_device_open(engine, headphones_info.id, &cue);       /* from fa_device_get_info */
fa_device_start(room);
fa_device_start(cue);

fa_stream_attach(now_playing, room, NULL);
fa_stream_play(now_playing);

fa_stream_attach(next_song, cue, NULL);                 /* preview it */
fa_stream_play(next_song);

/* Put the previewed song on air where it is: attaching to the other device
 * keeps its position (and it keeps playing). */
fa_stream_attach(next_song, room, NULL);
```

```csharp
var headphones = engine.OutputDevices.First(d => d.Name.Contains("Headphones"));
using var room = engine.OpenOutput();               // the main output
using var cue = engine.OpenOutput(headphones);      // stays on the headphones

nowPlaying.PlayOn(room);
nextSong.PlayOn(cue);                               // preview
nextSong.PlayOn(room);                              // on air, from where it is
```

A stream plays on one device at a time. To hear the same song in both places (the room and the host's headphones), open it twice and play one copy on each device. Two devices run on separate hardware clocks, so the copies can drift apart by a few milliseconds over a long song. For a monitor that follows the room exactly, use a headphone socket that mirrors the speakers on the same sound card.

## Silent output for tests and servers

Set `FA_ENGINE_NULL_OUTPUT` in `fa_engine_config.flags` (in .NET, `new AudioEngineOptions { NullOutput = true }`). Devices then play into a silent output that still runs in real time on its own thread. Streams advance, end and raise events exactly as they would on speakers. Use it for automated tests, CI machines without sound hardware, and headless services.

```c
fa_engine_config cfg;
fa_engine_config_init(&cfg);
cfg.flags = FA_ENGINE_NULL_OUTPUT;
fa_engine_create(&cfg, &engine);
```

```csharp
using var engine = AudioEngine.Create(new AudioEngineOptions { NullOutput = true });
```

## Behaviour

| Call | Behaviour |
|---|---|
| `fa_device_start` on a running device | `FA_OK`, nothing happens |
| `fa_device_stop` on a stopped device | `FA_OK`, nothing happens |
| `fa_device_stop` with streams playing | Output goes silent. Streams keep their state and position, and continue on the next start |
| `fa_device_close` with streams attached | Streams are detached, keep their position, and can be attached to another device |

## When the device changes or goes away

| What happens | What FatzMedia.Audio does |
|---|---|
| The system default changes (a headset plugged in) and the device was opened as the default (`device_id` NULL, .NET `OpenOutput()`) | Windows (WASAPI) and macOS/iOS (Core Audio) move the output to the new default by themselves; every stream on it gets `FA_EVENT_DEVICE_CHANGED` with value 0 (.NET `DeviceChanged`). On Linux, PulseAudio and PipeWire move the stream themselves without telling apps, so no event; plain ALSA doesn't follow |
| The device is unplugged or disabled while started (a chosen USB interface, or the default on a system that doesn't reroute) | Without `FA_DEVICE_NO_FALLBACK` (for that, see [below](#no-fallback-an-output-that-never-moves)), the engine reopens the output on the system default at the same mix rate. Streams stay attached and play on from where they were, the device clock keeps counting, and every stream gets `FA_EVENT_DEVICE_CHANGED` with value 1. The `fa_device*` stays valid: from then on it is the default device, with the master volume you set (`fa_device_set_volume`). The system gets about 0.3 s to reroute a default device itself first, so a default output is never reopened twice |
| No output is available at all | Silence; the engine tries again every second, and the device starts by itself once an output appears (`fa_device_is_started` keeps reporting what you asked for, and `fa_device_set_volume` still takes a volume for it) |

The latency can differ on the new output; `fa_device_get_latency` and the presentation clock pick it up at once. A device that comes back (the USB interface plugged in again) is not switched back to by itself: notice it in the device list and move the output back with `fa_device_move` (below).

## No fallback: an output that never moves

A headphone preview (a cue) must never be heard in the room. Open it with `FA_DEVICE_NO_FALLBACK` (.NET
`OutputOptions.NoFallback`) and a device id: the output then plays on that device and nowhere else.

| What happens | What FatzMedia.Audio does |
|---|---|
| The device is unplugged or disabled while started | The output goes silent at once (the next audio callback writes silence), and the engine closes and stops it. Nothing is reopened on the default, not even for a moment. Every stream on it gets `FA_EVENT_DEVICE_CHANGED` with value 2; the streams stay attached and no longer advance |
| The system moves the stream to another device itself (AAudio reopens a lost stream on the default; iOS changes the route) | The same: silent at once, then closed and stopped. On AAudio the reopened stream is never started. On iOS this happens on every route change, even one that leaves the output where it was (a category change, waking from sleep), because the backend does not say why the route changed; not yet tested on a device |
| The device goes away while the output is stopped | Nothing is heard; the next `fa_device_start` (or a stream played on it) fails with `FA_ERROR_DEVICE` |
| The device comes back | Nothing happens by itself. `fa_device_start` keeps returning `FA_ERROR_DEVICE` until the app calls `fa_device_move` with a device id; the output is then open again, stopped, and plays after `fa_device_start` |

No event is raised when no stream is attached: watch the device list, or check the result of `fa_device_start`.
`FA_DEVICE_NO_FALLBACK` needs a device id (`FA_ERROR_INVALID_ARG` for NULL or an empty id), and `fa_device_move` on such
an output needs one too. On Android, AAudio lists a single device whose id is empty: it is the default under another
name, so there is no other device to keep it from and it cannot be opened with the flag (FatzMedia.Video opens it as
before, without the flag). Outputs opened with `fa_device_open` are unchanged.

```c
fa_device* cue;
if (fa_device_open_ex(engine, headphones_info.id, FA_DEVICE_NO_FALLBACK, &cue) != FA_OK)
    return;                                      /* the headphones are not there: no cue */
fa_stream_attach(next_song, cue, NULL);
fa_stream_play(next_song);
fa_device_start(cue);
/* In the stream's event callback: FA_EVENT_DEVICE_CHANGED with value 2 = the cue is gone. */
```

```csharp
using var cue = engine.OpenOutput(headphones, OutputOptions.NoFallback);
nextSong.DeviceChanged += (_, e) =>
{
    if (e.Value == 2) ShowCueLost();             // already silent and stopped
};
nextSong.PlayOn(cue);
```

A DJ mixer has the same for its master and its headphones: `FA_MIXER_NO_FALLBACK`
([DJ mixer](dj-mixer.md#no-fallback-the-sound-stays-where-it-was-put)).

## Moving the output to another device

`fa_device_move` moves a running device to another output (an id from `fa_device_list`, or NULL for the system
default, which it then follows) at the same mix rate. Everything on it plays on: streams keep their position, buses
and the clock go on, volume and mute stay; the gap is about one device start. The usual use is bringing the sound
back to the output the user chose when it returns: remember its id when it goes away (the engine has reopened the
device on the default), watch the device list, and move back once the id is there again. No
`FA_EVENT_DEVICE_CHANGED` is raised for a move: the app asked for it. When the new output cannot be opened, the
call returns `FA_ERROR_DEVICE` and the device stays where it was.

```c
/* chosen_id: the id the user picked, kept while it was away */
fa_device_info now[64];
uint32_t count = 0, i;
now[0].struct_size = sizeof(now[0]);
fa_device_list(engine, FA_DEVICE_PLAYBACK, now, 64, &count);
for (i = 0; i < count && i < 64; i++)
    if (strcmp(now[i].id, chosen_id) == 0 && fa_device_move(device, chosen_id) == FA_OK)
        break;   /* back on the chosen output */
```

```csharp
var back = engine.ListDevices(DeviceKind.Playback).FirstOrDefault(d => d.Id == chosenId);
if (back is not null)
    output.MoveTo(back);   // back on the chosen output
```

## Watching the device list

To notice devices plugged in or removed, or a new system default (to refresh a device picker), compare
`fa_device_list` with its previous result about once a second. It enumerates once and does not query formats
(`native_sample_rate` and `native_channels` are 0), so it is cheap enough to poll; `fa_device_get_info` gives the
formats of one device. There is no notification callback: polling works the same on every backend.

```c
fa_device_info now[64];
uint32_t count = 0;
now[0].struct_size = sizeof(now[0]);          /* each element is this size */
fa_device_list(engine, FA_DEVICE_PLAYBACK, now, 64, &count);
/* count may exceed 64: call again with a larger array. Compare ids and is_default with the last look. */
```

```csharp
var before = engine.ListDevices(DeviceKind.Playback);
// a second later
var now = engine.ListDevices(DeviceKind.Playback);
foreach (var added in now.Where(d => before.All(b => b.Id != d.Id)))
    Console.WriteLine($"Plugged in: {added.Name}");
var newDefault = now.FirstOrDefault(d => d.IsDefault);
```

## Pitfalls

- Close every stream and device before `fa_engine_destroy`. In .NET the handles do this for you in any dispose order.
