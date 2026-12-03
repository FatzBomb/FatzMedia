# Karaoke audio: balance, MPX channel select and vocal removal

Three small controls a karaoke host needs on the stereo track itself:

| You want | Use | Where it works |
|---|---|---|
| Move the sound toward one speaker without changing its level at the middle | **Balance**: `FA_PARAM_PAN` (`stream.Pan`, `bus.Pan`) | Streams and buses |
| A multiplex (MPX) karaoke track: music alone on one channel, music plus a guide vocal on the other. Play either channel on both speakers | **MPX**: `fa_stream_set_mpx` (`stream.Mpx`) | Streams |
| Take the singer out of an ordinary stereo song | **Vocal removal**: `fa_stream_set_vocal_removal` (`stream.VocalRemoval`) | Streams |

All three act at mix time, so a change is heard on the next audio callback (not after the decode-ahead buffer), never re-buffers and never moves the stream's position or clock.

```
decoded audio -> ring buffer -> vocal removal -> MPX select -> equalizer
                                                        -> volume, balance, fades -> bus -> device
```

## Balance

`FA_PARAM_PAN` is a true balance control from -1 to 1:

| Value | You hear |
|---|---|
| -1 | the left side only |
| -0.5 | the left side as it is, the right side at half |
| 0 | both sides exactly as they are |
| 0.5 | the left side at half, the right side as it is |
| 1 | the right side only |

Only the opposite side is turned down; the near side is never boosted or cut, and there is no equal-power law that would dip or lift the middle. A centered signal therefore plays at its own level at 0. Like volume it glides over 5 ms, and it takes the same ramps and curves ([volume, pan and ramps](ramps.md)). Buses have it too ([buses](buses.md)). The name is still "pan" in the API; the behaviour is the balance control a mixing desk has.

```c
fa_stream_set_param(song, FA_PARAM_PAN, -1.0f);                         /* left speaker only */
fa_ramp shape = { FA_CURVE_SCURVE };
fa_stream_ramp_param(song, FA_PARAM_PAN, 1.0f, 2000000000LL, 0, &shape); /* sweep to the right over 2 s */
```

```csharp
song.Pan = -1f;                                                  // left side only
await song.RampAsync(AudioParameter.Pan, 1f, TimeSpan.FromSeconds(2), Curve.SCurve);
```

## MPX: pick a channel of the file

A multiplex karaoke track is a stereo file that is not meant to be heard as stereo: one channel holds the music, the other the music plus a guide vocal. `fa_stream_set_mpx` chooses which file channel plays, on both speakers:

| Mode (C) | .NET | Plays |
|---|---|---|
| `FA_MPX_OFF` | `MpxMode.Off` | Normal stereo: the file's left channel on the left speaker, its right channel on the right (the default) |
| `FA_MPX_LEFT_TO_BOTH` | `MpxMode.LeftToBoth` | The file's **left** channel on both speakers; the right channel is silent |
| `FA_MPX_RIGHT_TO_BOTH` | `MpxMode.RightToBoth` | The file's **right** channel on both speakers; the left channel is silent |

The names say which side of the *file* is heard, not which side holds the music. That differs between karaoke vendors (many put the music on the left and the guide vocal on the right, some the other way round), so your app decides: keep a per-song or per-library "music is on the left/right" setting, and map the guide-vocal checkbox to the two modes:

```c
/* This library keeps the music alone on the LEFT channel, the guide vocal mixed into the RIGHT one. */
fa_stream_set_mpx(song, guide_vocal_on ? FA_MPX_RIGHT_TO_BOTH : FA_MPX_LEFT_TO_BOTH);
```

```csharp
// The same, with the music on the left of this song.
song.Mpx = guideVocal.Checked ? MpxMode.RightToBoth : MpxMode.LeftToBoth;
```

- It never re-buffers: the stream's position and every sample stay where they were, and the switch glides over 5 ms, so flipping the guide vocal on and off mid-song never clicks or skips. (`fa_stream_set_matrix` can route channels too, but it rebuilds the stream's buffer; use MPX for a live switch.)
- It can be set before the stream plays (the first sample is already in that mode), while it plays, and while it is paused.
- It works on the stereo the stream produces: after the channel matrix ([buses and the channel matrix](buses.md#channel-matrix)), before the equalizer. A mono file has the same signal on both sides, so every mode sounds the same.
- A channel played on both speakers keeps its own level (no 3 dB compensation); the other channel is simply left out.
- Not applied to decode-only reads (`fa_stream_read`).
- `fa_stream_get_mpx(stream, &mode)` (.NET `stream.Mpx`) reads the mode back. MPX is a property of one track, so the mode of an old stream is not carried to the next one: set it for every song that needs it (a player that applies one setting to each new stream must reset it for an ordinary stereo song, or that song plays one channel only).

```c
fa_mpx_mode mode;
fa_stream_get_mpx(song, &mode);   /* FA_MPX_OFF, FA_MPX_LEFT_TO_BOTH or FA_MPX_RIGHT_TO_BOTH */
```

## Vocal removal

`fa_stream_set_vocal_removal(stream, strength, bass_hz)` takes what sits in the middle of the stereo picture out of an ordinary stereo song: usually the lead vocal, which most mixes pan to the center. What sits at the sides stays where it was.

| Parameter | Range | Meaning |
|---|---|---|
| `strength` | 0 to 1 | 0 is off and changes nothing: the audio is bit for bit what it was. 1 is the strongest. 0.5 takes the centered content down about 6 dB. Clamped; NaN is an error |
| `bass_hz` | 0 to 2000 (default 150) | Everything below it is left alone, so the bass and kick drum (also in the middle of the mix) keep their weight. Content just above it fades into the effect over about a quarter octave. 0 keeps nothing. Clamped |

```c
fa_stream_set_vocal_removal(song, 1.0f, 150.0f);   /* singer out, bass kept */
fa_stream_set_vocal_removal(song, 0.5f, 150.0f);   /* singer about 6 dB down */
fa_stream_set_vocal_removal(song, 0.0f, 150.0f);   /* off: the recording exactly */

float strength, bass;
fa_stream_get_vocal_removal(song, &strength, &bass);
```

```csharp
song.VocalRemoval = 1f;               // singer out
song.VocalRemovalBassHz = 120f;       // keep more of the low end
song.SetVocalRemoval(0.5f, 150f);     // both at once
song.VocalRemoval = 0f;               // off
```

### How it works

It is a spectral center-channel extraction: no model, no training data, nothing to download. The two channels are cut into overlapping windows (2048 frames at up to 64 kHz, 4096 above, 75% overlap) and transformed. In every frequency bin the left and right values say how "center" that bin is: the same level and in phase means centered, a different level or a phase difference means panned or wide. A soft mask is made from that, smoothed across neighbouring bins and over time (so the result does not warble), kept off below the bass cutoff, and the common (mid) part it selects is subtracted from both channels. Only the common part is taken out, so each instrument keeps its own stereo position.

What to expect:

- A lead voice mixed to the center drops a lot. In the C tests (generated signals only) a sung voice with vibrato over panned instruments and wide ambience drops 21 dB, a plain centered tone more than 60 dB, and the panned instruments stay within 0.01 dB. Real mixes vary with how the voice was mixed and what else sits in the middle.
- Instruments and effects panned away from the center stay put.
- Anything else mixed to the center goes with the voice, only a little less: the snare, a center-panned lead guitar, the singer's reverb tail where it is centered. The bass cutoff keeps the low end. Backing vocals panned wide stay.
- It cannot separate a voice from an instrument in the same bin that both sit in the center. The usual limits of this method apply; a model-based separator would do better, and is a possible later addition.
- **Mono recordings pass through unchanged.** A stereo file whose two channels are practically the same (the difference between them 50 dB or more below the sum) is left alone, one a little less alike (35 to 50 dB) gets part of the effect: there is no center to take out of one channel, and taking it out would take out the song. A mono source (one channel) bypasses the effect entirely.

### Timing: no delay to compensate

A spectral processor needs the audio from after the moment it is working on, which would normally make the output late. FatzMedia.Audio avoids that: the effect runs in the mixer, on the audio the stream has already decoded ahead (the ring buffer), so it looks about 45 ms into the future of what is being heard. The processed audio is exactly the audio of the same moment: `fa_stream_get_position`, the clock, events, markers and lyric timing are unaffected, and so is A/V sync.

- Switching it on or off, a change of strength, and the first moments after a seek fade over about 40 ms, so there is never a click. A change is heard on the next callback, not after the decode-ahead buffer.
- It needs about 45 ms of decoded audio ahead of what is playing, so keep the decode-ahead buffer (`buffer_ms`, and the tempo `latency_ms` once tempo or key change is in use) at 80 ms or more; the defaults (500 ms and 150 ms) are far above that. File, web, disc and MIDI streams at the defaults always have enough. While a stream has less than that buffered (a push or live stream with a small buffer, or a ring that ran dry), the audio plays as it is, unprocessed. If the buffer runs short while the reducer is running, it fades back to the plain audio and waits for half a second of a full buffer before it returns, so a buffer that dips now and then does not make the voice come and go. A loop set while playing, a beat jump or a slip return restarts the reducer, and the voice can come through for about 40 ms while it fades in.
- The end of the stream is handled: the last frames come out processed, lined up with the source.
- Seeks, loops, pauses and reverse play carry on: the effect starts over after a seek (and fades in over the same 40 ms).
- It runs per stream, after the decode-ahead buffer and before the equalizer. Recording and encoding (`fa_encoder_attach_stream`) hear the processed audio.

### Cost

- One forward and one inverse FFT of 2048 points per 512 frames, per stream with the effect on: about 0.5% of one core on a desktop CPU (measured by the C test, which prints it). A stream with it off costs nothing.
- Memory: about 150 KB per stream that has ever turned it on (4096-point windows at rates above 64 kHz: about 300 KB), made on the API thread by the first call that sets a strength above 0 on an attached stream (or when a stream is attached with a strength already set). The audio thread never allocates, locks or waits.

### Pitfalls

- Setting a strength on a stream that is not attached to a device keeps the value; the reducer is made when the stream is attached. A stream moved to a device with another sample rate gets a new one.
- Vocal removal acts only on the stream as played on a device. Decode-only reads (`fa_stream_read`) return the audio as decoded.
- It processes the stereo the stream plays (after the channel matrix) and comes before the MPX select, so both can be on at once, but an MPX file already has its vocal on one channel: use MPX for those and vocal removal for ordinary stereo songs.
- If a stream's stereo is "wide" by a fake stereo effect (a mono recording processed into stereo), the effect removes less than on a true mix; there is no fix for that at this level.

## Putting them together

```csharp
// A karaoke night: every song has a vocal on/off button; MPX files switch channel, ordinary songs get the reducer.
void SetGuideVocal(AudioStream song, bool vocalOn, bool isMpx, bool musicOnLeft)
{
    if (isMpx)
        song.Mpx = vocalOn == musicOnLeft ? MpxMode.RightToBoth : MpxMode.LeftToBoth;
    else
        song.VocalRemoval = vocalOn ? 0f : 1f;
}
```

## Try it

- The console sample `bindings/dotnet/samples/PlayFile` takes `--balance`, `--mpx off|left|right`, `--vocal 0..1` and `--bass hz`.
- The FatzMedia.Video test players (WPF, Avalonia and WinForms) have the same three controls in their Audio flyout: a balance slider with a Centre button, an MPX drop-down, a vocal removal slider and a bass cutoff box (`player.Karaoke`, [Karaoke audio in FatzMedia.Video](../../../Video/docs/site/articles/audio/karaoke.md)).

## See also

- [Volume, pan and ramps](ramps.md), [Buses and the channel matrix](buses.md), [Equalizer](equalizer.md)
- [CD+G karaoke graphics](cdg.md), [MIDI and karaoke files](midi.md), [Microphones](microphones.md)
