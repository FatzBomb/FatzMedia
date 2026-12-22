# Stage Update

Item: listening to a deck of the shared mixer (`FatzAudioMixerHost`) in the headphones
Date: 2026-12-22

## Status: implemented, pending manual smoke

A song on a deck can be heard in the headphones only, and be sent to the room from the same place. How to use it:
`docs/site/articles/audio/mixer-host.md`.

Decisions:
- One setting per deck (`AudioMixerDeckRoute`) instead of a cue switch beside a fader: "headphones only" can then not be left
  half set. It holds the fader down (`MixerFader.IsClosed`), so neither the player's volume nor a loaded song opens it.
- The headphones never carry the room's mix: FatzAudio's cue mix stays at 0 and the host has no setting for it.
- Headphones that can't be heard refuse the route with the reason and change nothing. That includes a lost room output: the
  headphones run on its clock, so they are silent too.
- Losing the headphones never opens a deck to the room.
- A deck parameter set while the deck has no sound applies at once in FatzAudio. It glided for 5 ms, so a fader closed just
  before `Play` let the start of the song into the room.
- The headphones have a meter in FatzAudio (`fa_mixer_get_cue_levels`): a deck's own is after its fader.
- `null` as the headphones' device is none, also when the mixer is made (it was the system default, which is the room's as a
  rule). FatzAudio closes them for good with `fa_mixer_close_cue_device`.
- A player's fade in on a deck asked for before `Play` is the native ramp, which waits for the song. It was timed, so it ran
  without the song and through a lost output. A fade out without a playing song stays timed: nobody would end the wait.
- A slow device keeps only its own call waiting. FatzAudio opens headphones and the room's output under gates of their own,
  not the mixer's lock (measured with a 1.5 s open: a volume waited for all of it before), and the host has one gate per
  output, so returning speakers never wait for headphones. A latency mode change still holds the lock: it reopens everything.
- A disposed player can't reach its deck any more. A song that was still opening on another thread, or a volume or stream from
  one of its push outputs, landed on the deck after its reset: on the next player's song. The lease now checks and resets
  under one lock.
- `SimulatedAudioDevices` is public so that applications can test their handling of lost devices without reflection. It does
  not give access to the FatzAudio mixer behind the host.

Tests (real FatzAudio on simulated devices): `FatzAudioMixerCueNativeTests`; the fades before `Play` and the route with video
and karaoke ZIPs in `FatzAudioMixerPlayerNativeTests`. In Audio: the cue's meter, closing the headphones, the cue-only deck
with lost outputs and the fader closed before a start in `test_mixer.c`. A freed deck and what its last player still does:
`FatzAudioMixerHostNativeTests`.

Manual smoke (generated or scratch audio only, low volume; needs an application that uses the host and USB headphones):
1. A song in the room, another in `CueOnly`: only the headphones hear it, from its first moment. Change its volume, seek, load
   another one: still nothing in the room.
2. Choose `Room`: it is in the room from the same place without a click, and gone from the headphones.
3. Unplug the headphones during `CueOnly`: the room's song goes on alone. Plug them in and call `TryReopenCue`.
4. Unplug the speakers during `CueOnly`: the room's song is never in the headphones.
