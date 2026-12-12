# Stage 065A slice 2: screen backgrounds (FatzMedia.Backgrounds, BackgroundView)

Status: implemented; tested headless on Windows, pending the owner's manual smoke (through TriviaBomb's theme screens).

## Why
The owner (2026-12-12): every screen has its own background, which can be a video, a picture, a colour, a drawn backdrop
or layers of them. Every kind has colour controls (hue, saturation, brightness); a backdrop also has its own settings,
opened with Edit. TriviaBomb's themes keep one background per screen (and games, rounds and questions can change it),
so the background has to be data its storage code can keep.

## What changed
- New package `FatzMedia.Backgrounds` (no references, no packages; README in the project folder):
  - `Background`: `Kind` (`Colour`, `Picture`, `Video`, `Backdrop`, `Layers`), `Source` (a colour code or a file name, kept
    as given: the app resolves names), `Adjust`, `Backdrop` (that backdrop's own settings), `Opacity`, `Layers` (bottom
    first); `Check()` (plain-words problems: unknown kind, bad colour code, no file, empty layers, a video or layers as a
    layer, controls or opacity out of range, settings on the wrong kind); `HasVideo`; value equality.
  - `ColourAdjust` (hue -180 to 180 degrees, saturation and brightness 0 to 200 percent, 100 as made): `ToColorMatrix()`
    for Skia (hue, then saturation, then brightness; Rec. 709 weights), `Apply` for one colour, and the factors for
    FatzMedia.Video's `BaseVisualTransform` (hue degrees, saturation, red / green / blue gains).
  - `BackdropSettings` (speed, colours and numbers by uniform name; anything left out keeps the file's), `ColourCode`
    (`#RRGGBB`), `BackgroundJson` (writes only what is set, kinds in words; `Read` checks and throws
    `InvalidDataException`).
- `FatzMedia.Backdrops.Avalonia` references it:
  - `BackdropChanges.Apply` / `Between`: a background's backdrop settings put on a backdrop, and worked out from an
    edited one (only what differs).
  - `BackgroundView` (`Background`, `IsPaused`, `ResolvePath`, `Problems`, `Loading`, `BackgroundLoaded`): files read
    and pictures decoded off the UI thread, drawn on the render thread (`BackgroundScene`, `BackgroundVisualHandler`):
    a colour fills, a picture fills cropped (never stretched), a backdrop draws with its settings, layers draw bottom
    first through each one's opacity, each with its colour controls (Skia colour matrix; the whole background's
    controls and opacity go on the layers drawn together, so they fade as one picture). Each backdrop layer keeps its own time across changes. A part that cannot be shown is
    left out and named in `Problems`. A video draws nothing: the app plays it. Frame times go to the same meter and
    instrument as `BackdropView` (`FatzMedia.Backdrops`, `backdrop.ms`).
- `check-core-boundary.ps1`: `FatzMedia.Backgrounds` (no references), the backdrops package now references it. CI: 16
  packages. Both solutions list the project.

## Tests
`FatzMedia.Backdrops.Avalonia.Tests` (70, 33 new): the JSON (only what is set, layers, twelve kinds of refused input), the
colour controls (as made, grey, darker, brighter, hue turns, clamping), colour codes, backdrop settings both ways, and
the view headless (a colour with its controls, a picture cropped, a backdrop with the background's own settings and its
file unchanged, layers through opacity, layers fading as one picture, a missing file left out and named, an unexpected failure
showing nothing and named, a video drawing nothing).

## Manual smoke (Windows)
Through TriviaBomb, once its Settings > Theme page uses backgrounds (TriviaBomb's own PR has its steps):
1. A screen given a colour, a picture and a backdrop shows each, filling the screen; a picture is cropped, not stretched.
2. The hue, saturation and brightness sliders change the preview and the audience screen at once; a moving backdrop
   does not jump back to its start.
