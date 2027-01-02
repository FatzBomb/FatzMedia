# Stage 065A (active) - Drawn backdrops

Owner 2026-12-11 (asked from TriviaBomb's title curtain): moving backgrounds made by a Skia shader, saved as files that
both apps load where a looping background video would go. Backdrops save a lot against video (no decoding, a few
kilobytes, any screen size).

- **Its own package**, `FatzMedia.Backdrops.Avalonia`, beside the engine and independent of it (no project
  references), like `FatzMedia.Motion.Avalonia`. The video engine itself does not play backdrops: its renderers decode
  and compose video, and a shader would have to be turned into frames and copied in each frame, which throws the saving
  away. An app makes it seamless instead: `BackdropFile.IsBackdrop(path)` sends a `.backdrop` to a `BackdropView`
  stacked with the video surface, anything else to the player (owner, 2026-12-11).
- **The file**: `.backdrop`, a zip of `backdrop.json` (name, speed, colours, numbers, `maxDrawnWidth`) and
  `shader.sksl`. Skia's shader language through the libSkiaSharp Avalonia already ships: no new package, $0.
- Drawn on Avalonia's **render thread**; the backdrop's time runs on across changes, so a colour or speed change while it
  plays does not restart it.
- First user: TriviaBomb's title curtain (its own shader until now) becomes the first backdrop file. Kamujo later
  (owner, 2026-12-11); there the CD+G lyrics are drawn inside the engine over its background, so a backdrop under them
  needs the player's see-through background (`TransparentBackground`; checked 2027-01-02, `updates/043A_3`).
- Not in scope now: pictures inside a backdrop (TrikWorx's painted backgrounds with moving light), colour effects
  (cycle, rainbow, wave: one layer over any backdrop, when the apps' colour-effect settings are built), the engine's
  colour adjustments (hue, brightness, ...) on backdrops, a Backdrop row in the test players.
- **Screen backgrounds** (owner 2026-12-12, slice 2): every screen of an app has its own background, which can be a
  video, a picture, a colour, a drawn backdrop or layers of them, each with colour controls (hue, saturation,
  brightness); a backdrop also has its own settings, changed per background (the app's Edit). The description is
  plain data in its own package, `FatzMedia.Backgrounds` (no references, so an app's storage code keeps it in its theme
  and game files), and `BackgroundView` in the backdrops package draws every kind but video, which the app plays with
  its FatzMedia.Video player (the same colour controls map onto `BaseVisualTransform`).

## Slices
- **Slice 1 (implemented, pending manual smoke):** `Backdrop`, `BackdropFile`, `BackdropRenderer` (compile once per
  shader, check settings against the shader, draw offscreen or stretched for wide screens), the `BackdropView` control,
  tests. `updates/065A_1/StageUpdate.md`.
- **Slice 2 (implemented, pending manual smoke):** `FatzMedia.Backgrounds` (`Background`, `BackgroundKind`,
  `ColourAdjust`, `BackdropSettings`, `ColourCode`, `BackgroundJson`), `BackdropChanges`, `BackgroundView`, tests.
  `updates/065A_2/StageUpdate.md`.
- Next, as the apps need them: colour effects, pictures inside a backdrop and a layered-scene type (TrikWorx's 250
  scenes as the test set; owner approved 2026-12-11), video as a layer, a Backdrop row in the Avalonia test player.
