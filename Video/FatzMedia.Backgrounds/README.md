# FatzMedia.Backgrounds

A screen's background as data: what it is, its file or colour, its colour controls and, for a drawn backdrop, its own
settings. An app keeps it in its theme or game files (as JSON, `BackgroundJson`) and draws it with
`FatzMedia.Backdrops.Avalonia`'s `BackgroundView` (colour, picture, backdrop, layers) or its own FatzMedia.Video player
(video). No UI and no media engine here, so an app's storage code can use it.

## Kinds

| Kind | `source` | Drawn by |
|---|---|---|
| `colour` | its code, `#RRGGBB` | `BackgroundView` |
| `picture` | a picture file; fills the screen, cropped, never stretched | `BackgroundView` |
| `video` | a video file, looping | the app's FatzMedia.Video player |
| `backdrop` | a `.backdrop` file (FatzMedia.Backdrops.Avalonia) | `BackgroundView` |
| `layers` | none: `layers` lists the backgrounds, bottom first | `BackgroundView` |

A layer can be a colour, picture or backdrop, with its own `opacity` (0 to 1); a video or layers cannot be a layer.
File names are kept as given: the app decides what a name that is not a full path is relative to
(`BackgroundView.ResolvePath`).

## Colour controls

Every kind takes `adjust`: `hue` (degrees round the colour wheel, -180 to 180), `saturation` and `brightness` (percent,
0 to 200; 100 as made). `ColourAdjust.ToColorMatrix()` gives the Skia colour matrix (hue, then saturation, then
brightness). For a video, set FatzMedia.Video's `BaseVisualTransform` from it: `HueDegrees = Hue`,
`Saturation = SaturationFactor`, and the red, green and blue gains to `BrightnessFactor`.

## A backdrop's own settings

`backdrop` changes the backdrop file's settings for this background only (the file is not changed): `speed`, `colours`
(by uniform name, `#RRGGBB`) and `numbers` (by uniform name). Anything left out keeps the file's value.

## JSON

Only what is set is written:

```json
{
  "kind": "backdrop",
  "source": "Blue stage curtain.backdrop",
  "adjust": { "hue": -24, "saturation": 100, "brightness": 85 },
  "backdrop": { "speed": 0.5, "colours": { "mid": "#990000" }, "numbers": { "pleats": 80 } }
}
```

`BackgroundJson.Read` checks what it reads (`Background.Check`) and throws `InvalidDataException` with plain words when
it is not a whole background. An app embedding the background in its own JSON uses `BackgroundJson.Options` for it.
