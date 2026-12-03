# Stage Update

Item: karaoke audio in the players (FatzMedia.Audio PR 56: balance, MPX channel select, vocal removal)
Date: 2026-12-02

## Status: implemented, pending manual smoke

`PlayerCore.Karaoke` (`AudioKaraokeSettings`: `Balance`, `Mpx`, `VocalRemoval`, `VocalBassHz`; `KaraokeChanged`) and
the three test players' Audio flyouts (WPF, Avalonia, WinForms) now drive FatzMedia.Audio's new controls.
Defaults change nothing (vocal removal 0 is bit-exact off).

Decisions:
- A separate `IAudioKaraokeHost` next to `IAudioFilterHost`, so existing engines and test doubles are untouched; the
  FatzAudio engine, the push output, `VideoAudioEngine` and `SoundtrackAudioEngine` implement it the way they implement the
  equalizer. Settings are kept by the engine and applied on every open (like the equalizer), by `PlayerCore` mode switches and
  after `Reset` (events raised with `PlayerReset`).
- The balance is the player's bus pan (like the volume), so it holds across streams; MPX and vocal removal are set on the open
  stream (`FatzAudioMappings.ApplyKaraoke`).
- The view model (`PlayerViewModel.Karaoke.cs`) holds `Balance` (-1..1, `CenterBalanceCommand`), `Mpx` (`MpxChoices`: Off (stereo),
  Left to both, Right to both), `VocalRemoval` (0..1) and `VocalBassHz` (0..2000, default 150); the hosts only bind them. No
  startup option was added.

Manual smoke (generated or scratch audio only):
1. Play a stereo file in each test player, open the Audio flyout: moving Balance to -1 silences the right speaker, Centre
   restores both; MPX Left to both / Right to both plays one channel of the file on both speakers and Off restores stereo, with
   no click when switching during playback.
2. Vocal removal at 1 on a song with a centred voice takes the voice down, the bass (below the Hz box) stays; 0 is the
   original. A mono file is unchanged.
3. Open another file: the settings carry over. Switch the player mode (Full, Audio) and press Reset: settings carry over and
   Reset returns them to the defaults.

Tests: `AudioKaraokeTests` (settings, player apply/events/no-op/next-load), `PlayerViewModelTests.Karaoke_...`,
`FatzAudioEngineNativeTests.Karaoke_ReachesTheOpenStream_AndLaterStreams` (native, runs where the library is built).
