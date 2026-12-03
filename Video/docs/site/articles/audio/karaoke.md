# Karaoke audio: balance, MPX and vocal removal

Three controls for the stereo track of karaoke songs, set together through <xref:FatzMedia.Video.AudioKaraokeSettings> on `player.Karaoke`. They apply live to the playing audio (local files and network streams), to the soundtrack of video files, and to every item loaded afterwards. The defaults change nothing: the audio is played exactly as it is.

| Setting | Values | What it does |
|---|---|---|
| `Balance` | -1 to 1 | -1 plays the left side only, 1 the right side only, 0 leaves both sides as they are. Only the opposite side is turned down; the near side is never boosted or cut. |
| `Mpx` | `Off`, `LeftToBoth`, `RightToBoth` | For multiplex karaoke tracks (music alone on one channel, music plus a guide vocal on the other): plays the file's left or its right channel on both speakers. The names say which side of the *file* is heard; your app decides which side holds the music. Switches without a click and without re-buffering. |
| `VocalRemoval` | 0 to 1 | Takes what sits in the middle of the stereo picture (usually the lead voice) out of ordinary stereo songs. 0 is off and bit-exact; mono audio is not changed. |
| `VocalBassHz` | 0 to 2000 (default 150) | Vocal removal leaves everything below this frequency alone, so the bass and kick keep their weight. |

Out-of-range values are clamped. `FatzMedia.Audio`'s [karaoke audio guide](https://github.com/FatzBomb/FatzMedia/blob/main/Audio/docs/features/karaoke-audio.md) explains how the vocal reducer works and what to expect from it.

```csharp
// A multiplex track whose music is on the left channel; the guide vocal is mixed into the right one.
void SetGuideVocal(PlayerCore player, bool vocalOn) =>
    player.Karaoke = player.Karaoke with { Mpx = vocalOn ? AudioMpxMode.RightToBoth : AudioMpxMode.LeftToBoth };

// An ordinary stereo song: singer out, bass kept.
player.Karaoke = new AudioKaraokeSettings { VocalRemoval = 1, VocalBassHz = 150 };

// A little to the right.
player.Karaoke = player.Karaoke with { Balance = 0.3 };

// Back to as recorded.
player.Karaoke = AudioKaraokeSettings.Default;
```

- Settings changed while no audio is open reach the engine on the next load; setting the same values again is a no-op.
- `KaraokeChanged` is raised on the thread that changed the value (after `Reset`, on an engine thread), with the previous and the new settings. A mode switch (`SetModeAsync`) and `Reset` keep and restore them like the equalizer.
- Vocal removal works ahead of what is heard, so the position, clock, lyrics and A/V sync are not affected.
- `Mpx` belongs to one track (which channel holds the guide vocal), but the setting stays on for the next item loaded. Reset it when you load an ordinary stereo song, or the song plays one channel only: `player.Karaoke = player.Karaoke with { Mpx = AudioMpxMode.Off };`. `Balance` and `VocalRemoval` are fair player-wide settings and can stay.
- Vocal removal needs about 45 ms of decoded audio ahead of the playing position, which the default decode-ahead (500 ms, and 150 ms with tempo or key change) provides many times over. If you tune the decode-ahead buffer for low latency, keep it at 80 ms or more or vocal removal does nothing. When the buffer runs short while it is on, it fades back to the plain audio and returns after half a second of a full buffer.
- The test players (WPF, Avalonia and WinForms) have all of it in the Audio flyout: a balance slider with a Centre button, an MPX drop-down, a vocal removal slider and a bass cutoff box.
