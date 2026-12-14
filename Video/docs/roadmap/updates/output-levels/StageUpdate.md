# Stage Update

Item: live output levels for a host's level meter (`PlayerCore.TryGetAudioOutputLevels`)
Date: 2026-12-13

## Status: implemented, pending manual smoke

`PlayerCore.TryGetAudioOutputLevels(out AudioOutputLevels)` reads the peak and RMS (left, right; last 50 ms) of the
player's FatzAudio output device, through FatzMedia.Audio's `OutputDevice.GetLevels`. Hosts poll it from a UI timer.

Decisions:
- One device per player carries every sound the player makes: the FatzAudio engine's songs (files, archive entries, MIDI
  and KAR, the audio of CD+G songs; the CD+G carrier stream is never played) on its bus, and video audio, soundtracks and
  network audio on push-output buses of the same device (`IPushAudioOutputSource`). Measuring the device covers them all;
  target fan-out is video only. The WebView2 web player plays its own sound and is not measured.
- Measured after the volumes and the limiter, so the meter follows what is heard (volume 0, pause, stop read silence).
- An internal `IAudioOutputLevelSource` next to `IAudioEngine`, so host engines and test doubles are untouched;
  `PlayerCore` resolves it with the session graph, drops it when a rebuild frees the graph, and answers false after Dispose.
- No engine lock is taken: the read never waits for a load. Spans on the stack, so nothing is allocated per call. A read
  racing Dispose is safe (the device handle is a SafeHandle) and returns false.

Tests: `AudioOutputLevelsTests` (player plumbing: engine values, no meter, Background mode, Dispose, Reset), and on the
real library and null output `FatzAudioEngineNativeTests.OutputLevels_*` (file, volume, pause, stop, archive entry, MIDI,
dispose) and `FatzAudioVideoAudioNativeTests.OutputLevels_*` (video audio through the push output, its volume, pause).

Manual smoke (generated or scratch audio only, low volume):
1. A host with a meter on `TryGetAudioOutputLevels` (Kamujo's player deck): play an MP3, a CD+G pair, a karaoke ZIP, a
   KAR and a video; the meter moves for each. Volume to 0: the meter drops to nothing. Pause and Stop: it goes dark.
2. Switch the output device (Reset): the meter keeps working on the new device.
