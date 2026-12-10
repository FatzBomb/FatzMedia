# FatzMedia.Motion.Avalonia

Motion graphics for Avalonia apps (stage 064A): plays Lottie animations with a see-through background, so they layer
over FatzMedia video (or anything else) in the same window. It is its own package: it does not reference the media
engine, and an app that never uses it never loads it. Video and motion graphics are used together by stacking the two
controls (video below, `MotionView` above).

- Player: Skia's Lottie player, `SkiaSharp.Skottie` (MIT). Its native code is part of the libSkiaSharp that Avalonia
  already ships, so this package adds no native library. Keep its version on the SkiaSharp that Avalonia.Skia uses.
- Files: Lottie `.json` (pictures it names are read from beside the file, or embedded as data) and dotLottie `.lottie`
  (versions 1 and 2: the first animation, with the pictures inside the zip).
- Drawing: on Avalonia's render thread (a composition custom visual), so an animation keeps time while the UI thread
  is busy. It draws only the animation; the parents' opacity is applied, so it fades with its screen.

## Using it

```xml
<Grid>
  <fbm:MediaSurface Player="{Binding Player}" />
  <motion:MotionView x:Name="Panels" Stretch="Uniform" />
</Grid>
```

```csharp
// Words for this play, by text layer name or {placeholder} in the text.
await Panels.LoadAsync(@"Intros\category-panels.json", new Dictionary<string, string>
{
    ["Cat1"] = "Movies", ["Cat2"] = "Music", ["Cat3"] = "Sports",
});
Panels.Finished += (_, _) => { /* the play reached its end and holds its last picture */ };
```

- `Source` / `TextSwaps` (bindable) or `LoadAsync(path, swaps)`: files are read on a background thread; a newer load
  replaces an older one still running. `AnimationLoaded` and `AnimationFailed` report the result.
- `AutoPlay` (default on), `IsLooping` (default off: one play, then the last picture stays), `PlaybackRate`,
  `Stretch` (default `Uniform`, centred).
- `Play()`, `Pause()`, `Stop()` (back to the first picture), `Replay()`, `Seek(time)`, `Unload()`; `Duration`,
  `Position`, `IsPlaying`. `Finished` is raised on the UI thread at the end of a play (never while looping).
- The animation is released when the view leaves the window and read again when it comes back. A view that stays in
  the window but hidden keeps playing unseen: use `AutoPlay="False"` and `Play()` when it is shown.
- `MotionAnimation` loads and draws an animation onto any Skia canvas (offscreen renders, tests).
- `MotionText.FindKeys(json)` lists what a file can take as swaps; `MotionText.Apply` does the swap on JSON text.

## Text that changes per play

`MotionText` writes the words into the animation's text layers before it is loaded:

- a text layer whose name equals a key gets the value as its whole text;
- `{key}` inside any text is replaced (`"Round {Round}"` becomes `"Round 3"`);
- a new line in a value becomes a line break; text in precompositions is covered.

Text drawn from fonts can show anything; the fonts are found by family name among the installed fonts. Text that a
file stores as glyph shapes (`chars`) can only show the letters it contains. Skottie also reads two extensions in a
text document: `"vj": 1` centres the text vertically in its box and `"rs": 2` shrinks text that is too long for its box
(the samples use both, so long category or team names fit).

## Not yet

- One clock per view: two views of the same animation (the audience screen and its mirror) start when each loads.
- Pictures can be swapped only by editing the file; colours likewise.
- Lottie expressions and some After Effects effects are not drawn by Skottie.
