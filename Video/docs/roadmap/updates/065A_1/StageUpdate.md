# Stage 065A slice 1: drawn backdrops (FatzMedia.Backdrops.Avalonia)

Status: implemented; tested headless on Windows, pending the owner's manual smoke (through TriviaBomb's title screen).

## What changed
- New package `FatzMedia.Backdrops.Avalonia` (no project references; `Avalonia` + `Avalonia.Skia` 12.1.4, no other
  package). README in the project folder (the file format, the shader's uniforms, what SkSL cannot do).
  - `Backdrop`: name, shader, speed, `MaxDrawnWidth`, colours (`BackdropColour`: uniform, label, colour) and numbers
    (`BackdropNumber`: uniform, label, value, range); immutable, `WithColour` / `WithNumber`, value equality.
  - `BackdropFile`: `.backdrop` = zip of `backdrop.json` (format 1) and `shader.sksl`; `Load` / `LoadAsync` / `Read`,
    `Save` (written beside, then moved in) / `Write`, `Parse`, `Settings`, `IsBackdrop`. Damaged or newer files are
    refused with a message (`InvalidDataException`).
  - `BackdropRenderer`: compiles each distinct shader once (shared), lists `Problems` (does not compile, a setting
    feeding a uniform the shader lacks or of the wrong type, a uniform with no value, `uniform shader` children), draws a
    frame at a time (`size`, `time` wrapped at an hour, colours as rgb, numbers), or the first colour when it cannot;
    a second `Render` works out at `MaxDrawnWidth` and stretches on wider screens (the TriviaBomb curtain's way).
  - `BackdropView`: frame times on the meter `FatzMedia.Backdrops` (`backdrop.ms`); `Source` (file, loaded on a background thread; `BackdropLoaded`, `BackdropFailed`), `Backdrop`
    (live changes), `IsPaused`, `Renderer`, `Problems`, `LoadAsync`. Draws on the render thread with its own time
    (speed scales each step), the parents' opacity applied; released on leaving the window, made again on return.
- `check-core-boundary.ps1`: the two projects (the package with no references). CI: 15 packages; the Linux job builds
  and runs the backdrop tests. Both solutions list the projects.

## Tests
`FatzMedia.Backdrops.Avalonia.Tests` (37): the file (round trip through a stream and a file, the zip's two parts,
defaults, nine kinds of damaged settings, a part too large, not a zip, a zip with no settings, `IsBackdrop`, `WithColour` / `WithNumber`),
the renderer offscreen (a colour, the size, a number and time reaching the shader, the hour wrap, still backdrops, a
shader that does not compile, settings that do not fit, the stretch on a wide screen), and the view in a headless window
(drawn on the render thread, a live change, a file loaded and shown, a missing file, a broken backdrop shown in its
first colour, leaving and rejoining the window).

## Manual smoke (Windows)
Through TriviaBomb (its title screen draws the curtain from a `.backdrop` file; TriviaBomb's own PR has its steps):
1. The title screen's curtain looks and moves as before.
2. Change its speed and a colour in TriviaBomb's Backdrops window: the preview and the title screen change at once,
   without the curtain jumping back to its start.
