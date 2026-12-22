# Stage Update

Item: players on the decks of one shared mixer (`FatzAudioMixerHost`), and `PlayerCore.SetBeatGrid`
Date: 2026-12-22

## Status: implemented, pending manual smoke

An application makes one `FatzAudioMixerHost` and gives each player a deck as its `AudioEngineFactory`. The player then
plays all its sound there. How to use it: `docs/site/articles/audio/mixer-host.md`.

Decisions:
- The existing `AudioEngineFactory` setting is the setting: a deck is a factory. Default players take the code path they
  took before, and Core's configuration knows nothing of mixers. No FatzMedia.Audio type is in the public API.
- One lease per player: a second player on a taken deck gets no sound and `AudioEngineProblem` says so. A disposed player
  leaves the deck empty with its fader up.
- Volume is the deck's fader, balance the stream's pan (a deck has none; the law is the same), fades stay on the stream.
  Both decks are off the crossfader's sides (Thru), or each would play 3 dB down in the middle.
- FatzAudio's normalization is one setting per engine, so on a mixer it is on while no player has `Normalize` off. A
  switch per deck needs a small addition to FatzAudio.
- The only limiter is the mixer's, on the master, always on. A private player with normalization off has none.
- The mixer is always pinned to real device ids (`null` is resolved when it opens), except where devices have no ids
  (Android). Second-device headphones that can't be had never fail it: `FA_MIXER_CUE_OPTIONAL`, new in FatzAudio, lets them
  be opened later without making the mixer again.
- A lost device stops nothing for good, unlike a private `NoFallback` player: the songs wait on their decks. FatzAudio has
  no notice of a device that arrives, so the device list is read once a second (as the player's own watch does), only
  while an output waits for its device.
- `SetBeatGrid` passes the application's grid to FatzAudio's stream (it had the setter already). There is no setter for a key.

Not in this step: sending a deck to the headphones (LISTEN) and its volume, timed volume moves, level events. The
headphones are opened and kept, but silent.

Tests (real FatzAudio on its null output): `FatzAudioMixerHostNativeTests` (devices, headphones missing or on the room's
device, master and cue lost and back, loss during a deck fade, leases, dispose order) and `FatzAudioMixerPlayerNativeTests`
(whole players: a video and a karaoke ZIP at once, every kind of song on one deck, controls, fades, beat grids, a player
without a deck beside the mixer, the mixer disposed first). In Audio: `test_cue_optional` in `test_mixer.c`.

Manual smoke (generated or scratch audio only, low volume; needs an application that uses the host, such as Kamujo):
1. A song on each deck: both are heard, each volume moves only its own; a video's picture stays with its sound.
2. Unplug the room's USB device during a song: silence, nothing on another device, the event. Plug it in: the event; reopen:
   the song goes on from where it stood.
3. The same with USB headphones: the room plays on throughout.
4. Speakers and headphones set to the same device: the room plays and `CueProblem` says why there are no headphones.
