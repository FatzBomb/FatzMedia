# Stage 064A slice 1: Lottie player (FatzMedia.Motion.Avalonia)

Status: implemented; CI-tested (Windows and Linux, headless), pending the owner's manual smoke.

## What changed
- New package `FatzMedia.Motion.Avalonia` (no project references; `Avalonia` + `Avalonia.Skia` 12.1.4,
  `SkiaSharp.Skottie` 3.119.4, the SkiaSharp version Avalonia.Skia 12.1.4 uses). README in the project folder.
  - `MotionAnimation`: loads `.json` (pictures from beside the file or embedded as data) and `.lottie` (versions 1
    and 2: the manifest's first animation, else the first one in the zip; its pictures are embedded as data, nothing is
    unpacked to disk); `Duration`, `FrameRate`, `Width`, `Height`, `TextKeys`; `Render(canvas, rect, time)` holds the
    last picture at the end. Thread-safe `Render` / `Dispose`.
  - `MotionText`: text swaps by text-layer name or `{placeholder}`, in every keyframe and in precompositions;
    `FindKeys`; `ParsePairs` for the test player's box.
  - `MotionView`: `Source`, `TextSwaps`, `AutoPlay` (on), `IsLooping` (off: one play, then the last picture),
    `PlaybackRate`, `Stretch` (Uniform, centred); `LoadAsync`, `Play`, `Pause`, `Stop`, `Replay`, `Seek`, `Unload`;
    `AnimationLoaded`, `AnimationFailed`, `Finished`. Files load on a background thread; a newer load wins. The
    animation runs on the render thread (`CompositionCustomVisualHandler`, its own clock from `CompositionNow`) and
    draws through Avalonia's Skia canvas, with the parents' opacity. Released on leaving the window, reloaded on return.
- Samples (hand-made, `FatzMedia.Motion.Avalonia.Tests/Samples`): `category-panels.json` (six panels, `Cat1`-`Cat6`),
  `correct-burst.json` (`Team`), `pulse-loop.json`, `moving-box.json` (test). Text in the samples uses Skottie's
  `"vj": 1` (centred in its box) and `"rs": 2` (shrink to fit).
- Avalonia test player: a **Motion** row under the open bar (Motion..., a text box for swaps, Loop, Replay, Clear, and
  the file's length, size and text keys). The animation sits over the picture; the native web view (YouTube) still
  covers both. The samples are copied to `Samples\` beside the player.
- `check-core-boundary.ps1`: the new projects in the DAG (the Motion package with no references), and the check now
  accepts a project with no references. CI: 14 packages; the Linux job builds and runs the Motion tests.

## Tests
`FatzMedia.Motion.Avalonia.Tests`: text swaps and keys (10), clock and layout (9), loading and drawing real files
with Skottie offscreen (pixels at times, scaling, pictures beside a file and inside `.lottie` v1 / v2 / no manifest,
broken files, the samples, swapped text drawn: Windows only, needs Arial), and the view in a headless window (load,
transport, a frame drawn on the render thread over a blue background, `Finished` and the held last picture, looping,
a failed load, a newer load winning, release and reload on leaving and rejoining the window).

## Manual smoke (Windows)
1. Start the Avalonia test player and open a video (any file with a picture).
2. **Motion...** > `Samples\category-panels.json`. Six panels drop in over the playing video and stay; the row shows
   "3 s, 1920x1080, text keys: Cat1, {Cat1}, ...". The video keeps playing smoothly around and behind them.
3. In the text box type `Cat1=Movies; Cat2=Music; Cat3=Sports; Cat4=History; Cat5=Science; Cat6=A Very Long Category Name That Will Not Fit`
   and press Enter: the panels play again with the names; the long name shrinks to fit its panel.
4. **Replay** plays it again. Turn **Loop** on: it repeats.
5. **Motion...** > `Samples\correct-burst.json`, text `Team=The Quizzly Bears`: the ring, "CORRECT!" and the team name.
6. **Motion...** > `Samples\pulse-loop.json` with **Loop** on: a gold ring breathes, centred. Resize the window: it
   stays sharp at every size. Pause the video: the animation keeps going.
7. Go full screen (double-click the picture): the animation scales with the picture. **Clear** removes it.
