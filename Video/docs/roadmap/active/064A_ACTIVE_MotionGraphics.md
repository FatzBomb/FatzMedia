# Stage 064A (active) - Motion graphics (Lottie)

Owner 2026-12-10. Scope and choices: `D:\development\FatzBomb\work\fatzmedia\motion-graphics-scope-2026-12-10.md`.

- **Its own package**, `FatzMedia.Motion.Avalonia`, beside the engine and independent of it (no project references):
  an app that never shows an animation never loads it. Video and motion graphics are used together by stacking the
  two controls in one window (video below, animation above); the animation draws only itself, so the video shows
  through.
- **Lottie** (`.json`, dotLottie `.lottie`), played by Skia's own Lottie player `SkiaSharp.Skottie` (MIT, managed only;
  its native code is in the libSkiaSharp that Avalonia already ships). No new native library, $0.
- **Text per play**: words go into text layers by layer name or `{placeholder}` before loading (owner's use case: one
  round-intro background video, with live category panels on top instead of a new render for every game).
- Drawn on Avalonia's **render thread** (composition custom visual), so it keeps time while the UI thread is busy.
- Not in scope now: our own animation format, video with alpha, live 3D (glTF / three.js: see the scope note), a slide
  show (list of pictures, videos and animations), picture or colour swaps.

## Slices
- **Slice 1 (implemented, pending manual smoke):** `MotionAnimation` (load, text swaps, draw onto any Skia canvas),
  `MotionText`, the `MotionView` control (render-thread clock, play / pause / stop / seek / loop / rate / stretch,
  `Finished`), sample animations, tests, and a Motion row in the Avalonia test player. `updates/064A_1/StageUpdate.md`.
- Next, as the apps need them: one shared clock for two views of one animation (audience screen and its mirror),
  picture swaps, a slide show.
