# FatzMedia.Backdrops.Avalonia

Drawn backdrops for Avalonia apps (stage 065A): moving backgrounds made by a Skia shader rather than a looping video. A
backdrop is a few kilobytes of text, starts at once, plays at any screen size and costs no decoding; its colours, numbers
and speed can be changed while it plays. It is its own package: it does not reference the media engine, and an app that
never uses it never loads it.

- Files: `.backdrop`, a zip holding `backdrop.json` (name, speed, colours, numbers) and `shader.sksl` (the shader).
- Drawing: on Avalonia's render thread (a composition custom visual), so a backdrop keeps moving while the UI thread is
  busy. The parents' opacity is applied, so it fades with its screen. A soft backdrop can be worked out at a smaller
  width (`maxDrawnWidth`) and stretched to fit a big screen.
- Frame times: each frame's processor time goes to the histogram `backdrop.ms` on the meter `FatzMedia.Backdrops`
  (`System.Diagnostics.Metrics`; free while nothing listens), for an app's performance log.
- Skia's shader language (SkSL) only, through `Avalonia.Skia`'s own libSkiaSharp: no new native library.

## Using it

```xml
<Grid>
  <fbm:MediaSurface Player="{Binding Player}" IsVisible="{Binding !ShowsBackdrop}" />
  <backdrops:BackdropView Source="{Binding BackdropFile}" IsVisible="{Binding ShowsBackdrop}" />
</Grid>
```

A player that takes backdrop files as it takes videos checks the file first: `BackdropFile.IsBackdrop(path)` sends a
`.backdrop` to the `BackdropView` and anything else to the video player, so people pick either from the same lists.

```csharp
var backdrop = BackdropFile.Load(@"Backdrops\Blue stage curtain.backdrop");
view.Backdrop = backdrop.WithColour("mid", Colors.DarkRed) with { Speed = 0.5 };   // live: no restart
IReadOnlyList<string> problems = BackdropRenderer.Validate(backdrop);           // for an editor
using var renderer = new BackdropRenderer(backdrop);                             // offscreen: previews, tests
renderer.Render(canvas, new SKRect(0, 0, 320, 180), time: 4.0);
```

## The shader

A Skia runtime effect: `half4 main(float2 p)`, `p` in pixels from the top left. It may declare:

| Uniform | Type | Value |
|---|---|---|
| `size` | `float2` | The size it is drawn at, in pixels. |
| `time` | `float` | Seconds it has run, times the backdrop's speed; wraps round after an hour. |
| one per colour | `half3` or `float3` | Red, green, blue from 0 to 1. |
| one per number | `float` | The number. |

Every other uniform must have a value in the settings, and every setting must feed a uniform of the right type;
`BackdropRenderer.Problems` lists what does not fit. A backdrop that does not compile or fit is drawn in its first colour.

What SkSL cannot do (checked against SkiaSharp 3.119.4): no `fwidth`, `dFdx` or `dFdy` (work out an edge's width from
`size`, or sample twice); loop counts must be constants; no integer `%` (use `mod` on floats). Pictures inside a backdrop
(`uniform shader`) are not supported yet.

## `backdrop.json`

```json
{
  "format": 1,
  "name": "Blue stage curtain",
  "speed": 1,
  "maxDrawnWidth": 1280,
  "colours": [ { "uniform": "deep", "label": "Shadows", "value": "#000310" } ],
  "numbers": [ { "uniform": "pleats", "label": "Pleats", "value": 63, "min": 30, "max": 120 } ]
}
```

Only `format` and `name` are required. A label defaults to its uniform's name; a number is kept inside its range. A file
of a newer format is refused with a message, so an older program never half-draws one.
