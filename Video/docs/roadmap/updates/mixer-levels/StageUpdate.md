# Stage Update

Item: levels and timed volume moves of the shared mixer (`FatzAudioMixerHost`), and player fades run by it
Date: 2026-12-22

## Status: implemented, pending manual smoke

A deck and the room each have a meter to read and a volume that can be moved over a time and awaited. How to use it:
`docs/site/articles/audio/mixer-host.md`.

Decisions:
- Levels are read, not raised as events: a meter draws at its own rate, and the meter in FatzAudio already runs behind the
  sound. They are FatzAudio's own (`fa_deck_get_levels`, `fa_device_get_levels`); a deck read no longer waits for the mixer lock.
- FatzAudio had the ramps but no end to await. A tagged mixer or deck ramp now raises one `FA_EVENT_RAMP_DONE`, with
  `reached`; .NET has `DjDeck.RampAsync` and `DjMixer.RampAsync`.
- One `MixerFader` per volume owns every write to it, so each move ends exactly once: true at the target, false when it was
  cancelled or taken over. Cancelling holds the volume where it is.
- A deck's move is not the player's volume. Loading a song or setting the volume restores it, as step 2 already did, so a deck
  can't be left at a partial volume.
- A player's fade on a deck is one ramp of the song's volume, not chained ramps timed by `Task.Delay`. So it stands still with
  a paused song or a lost output, where the timers ran on. The timers still serve players without a deck (unchanged), fades
  started while nothing plays, and envelopes that go down and up again.
- A fade the song ends (or loops) under is done (true), as with the timed ramps, so a faded transition still loads the next
  song.
- An envelope's even points (up to 64) are kept exactly; uneven ones are sampled at 64 points.
- Headphones on outputs 3 and 4 went without an event when the room moved to a device that has none: now `Lost` and `Opened`.

Tests (real FatzAudio on its null output): in `FatzAudioMixerHostNativeTests` levels, moves (all curves, replaced, cancelled,
disposed, next song), headphones lost while idle and during moves; in `FatzAudioMixerPlayerNativeTests` fades of a WAV and a
video; `FatzAudioFadeCurveTests` and `AudioFadeRunnerTests` for the envelope. In Audio: meter accuracy, sample-accurate
ramps, ramp events and the headphones lost during moves in `test_mixer.c`; `RampAsync` in `DjMixerTests`.

Manual smoke (generated or scratch audio only, low volume; needs an application that uses the host):
1. A song on each deck, one faded down and the other up over 5 s with `EqualPower`: smooth, no clicks, also while the
   window is dragged or the application is busy.
2. Start a fade out and a fade in halfway: no jump in the sound.
3. Unplug USB headphones during a fade: the room's fade and both meters go on, and `DeviceChanged` says `Cue`, `Lost`.
