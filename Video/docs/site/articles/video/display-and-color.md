# Display and color

This article covers how the picture is fitted into the surface (<xref:FatzMedia.Video.VideoDisplayMode>), how to adjust its color (<xref:FatzMedia.Video.BaseVisualTransform>) and how HDR video is shown, on an ordinary SDR monitor and on an HDR monitor.

## Display modes

<xref:FatzMedia.Video.PlayerCore.VideoDisplayMode> controls how primary video is mapped into the presentation surface. It is a runtime property of the player, takes effect on the next presented frame, and applies to every surface of the player.

| Mode | Behavior |
| --- | --- |
| `Original` | The video at its native pixel size, centered. |
| `Zoom` (default) | Scaled uniformly so the whole frame is visible. Bars appear when the aspect ratios differ. |
| `Stretch` | Scaled non-uniformly to fill the surface exactly. This distorts the aspect ratio. |
| `ZoomToFill` | Scaled uniformly until the surface is filled. Excess edges are cropped. |

Background media (a looping video or image shown behind CD+G or overlays) ignores this setting and always uses `ZoomToFill`.

Inside the renderer the mode becomes a stretch mode for the composition (`Zoom` is `UniformFit`, `Stretch` is `Fill`, `ZoomToFill` is `UniformToFill`; see <xref:FatzMedia.Video.Core.Graphics.Composition.MediaCompositionStretchMode>). The destination rectangle is computed with the renderer-neutral <xref:FatzMedia.Video.Core.Graphics.Geometry.RectD> and clipped to the surface; <xref:FatzMedia.Video.Core.Graphics.Geometry.ViewportMapping> pairs the clipped destination with the matching crop of the source. A host never uses these directly. See [Extension and engine types](../reference/extension-and-engine-types.md).

```csharp
player.VideoDisplayMode = VideoDisplayMode.ZoomToFill;
```

Each adapter's `MediaSurface` has a `VideoDisplayMode` property (default `Zoom`) and forwards it to its player. Only a primary surface forwards it, so a second-screen surface never changes the mode the main window chose:

```xaml
<fbm:MediaSurface Player="{Binding Player}" VideoDisplayMode="ZoomToFill" />
```

### A video framed by a background

In Avalonia the surface is an ordinary control: give it any size and place, and whatever you put below it (a picture, a
drawn backdrop, an animation) shows all the way around, like a frame. Give the surface the video's own shape, so there are
no bars inside the frame. <xref:FatzMedia.Video.PlayerCore.TryGetVideoSize*> reads that shape once the video is loaded.

```xml
<Grid x:Name="Stage">
  <backdrops:BackdropView Source="{Binding BackdropFile}" />
  <Border x:Name="VideoFrame" BorderBrush="Gold" BorderThickness="6"
          HorizontalAlignment="Center" VerticalAlignment="Center">
    <fbm:MediaSurface x:Name="Surface" Player="{Binding Player}" />
  </Border>
</Grid>
```

```csharp
// After the load, and when Stage changes size: two thirds of the space, in the video's shape.
if (player.TryGetVideoSize(out var width, out var height))
{
    var scale = Math.Min(Stage.Bounds.Width / width, Stage.Bounds.Height / height) * 2 / 3;
    (Surface.Width, Surface.Height) = (width * scale, height * scale);
}
```

The size can change while the video plays, also in an animation between framed and full size. Keep the video's shape all the
way: until the next frame is drawn at the new size the last one is scaled to fit, and another shape would squeeze it for a
moment. Every step of such an animation makes the renderer allocate pictures of the new size, so check it on your slowest
computer. To go without the exact shape, switch `TransparentBackground` on and clear the surface's `Background`, and the
bars show the background instead (see [Backgrounds](../karaoke/backgrounds.md#your-own-background-behind-the-player)).

## Color adjustments

<xref:FatzMedia.Video.PlayerCore.BaseVisualTransform> adjusts the color of the base visual layer: the video or image, not the overlays drawn on top of it (CD+G graphics, subtitles and lyrics) unless you ask for them. It is a value type; assign a new one to change it. `BaseVisualTransform.Identity` (the default) leaves the picture unchanged.

| Property | Range | Neutral value |
| --- | --- | --- |
| `Brightness` | -1 to 1 | 0 |
| `Contrast` | 0 to 2 | 1 |
| `Saturation` | 0 to 2 | 1 |
| `HueDegrees` | -180 to 180 | 0 |
| `RedGain`, `GreenGain`, `BlueGain` | 0 to 2 | 1 |
| `IncludeOverlays` | `true` or `false` | `false` |

Values outside the range are clamped, and `NaN` falls back to the neutral value. With `IncludeOverlays` on, the transform applies to the whole composition including overlays.

```csharp
player.BaseVisualTransform = new BaseVisualTransform
{
    Brightness = 0.1f,
    Contrast = 1.15f,
    Saturation = 0.9f,
    HueDegrees = -5f,
};

player.BaseVisualTransform = BaseVisualTransform.Identity; // back to normal

player.BaseVisualTransformChanged += (_, e) =>
    Console.WriteLine($"brightness {e.PreviousValue.Brightness} -> {e.CurrentValue.Brightness}");
```

The change event is raised on the thread that set the value (after `Reset`, on an engine thread); marshal to the UI thread. A player reset (`Reset`) returns the transform to the identity and raises the event with `MediaChangeReason.PlayerReset`.

> [!WARNING]
> The Vulkan renderer does not support color transforms: a frame with a non-identity transform is not drawn. Use Direct3D11 or the Software renderer when you need them. See [Renderers](renderers.md).

## How a frame is converted to RGB

Decoded video is YCbCr, and two properties say how its values become RGB: the matrix (BT.601 for standard definition, BT.709 for high definition, BT.2020 for ultra high definition) and the range (limited, where luma 16 is black and 235 is white, or full, 0 to 255). Core reads both from the stream and hands them to the renderer with each hardware-decoded frame as a <xref:FatzMedia.Video.Core.Graphics.VideoColorSpace> made of a <xref:FatzMedia.Video.Core.Graphics.VideoColorMatrix> and a <xref:FatzMedia.Video.Core.Graphics.VideoColorRange>. When a stream does not say, `Resolve(width, height)` fills the gap the way most players do: BT.709 for frames at least 1280 wide or taller than 576, BT.601 otherwise, and limited range. The renderer converts with the result instead of leaving the choice to the graphics driver, which may assume another range and show the video washed out or crushed. A host does not set any of this.

## HDR video

HDR10 (PQ) and HLG video is tone mapped to SDR by default, using the BT.2390 curve, so that it is neither washed out nor clipped. A hardware-decoded frame is tone mapped on the GPU when the renderer can; software frames are tone mapped on the CPU. The decode diagnostic says which kind of video you have, for example `HDR10/PQ, tone mapped to SDR`.

Tune it with <xref:FatzMedia.Video.Core.Configuration.HdrToneMappingOptions> in the [configuration](../reference/configuration.md):

| Option | Default | Meaning |
| --- | --- | --- |
| `Disabled` | `false` | Show HDR video without tone mapping. It looks washed out. For comparison and diagnosis. |
| `ReferenceWhiteNits` | `0` (use 203) | The SDR target in nits. The source's range is compressed into `[0, ReferenceWhiteNits]`. Lower values make HDR video brighter, higher values darker. `0` means `HdrToneMappingOptions.DefaultReferenceWhiteNits` (203, BT.2408's HDR reference white). |
| `PreferCpu` | `false` | Tone map on the CPU even when the renderer could on the GPU; hardware-decoded frames are copied back. For comparison and diagnosis. |

```csharp
var configuration = new MediaPlayerConfiguration
{
    HdrToneMapping = new HdrToneMappingOptions(ReferenceWhiteNits: 250),
};
```

For HDR10 the source peak comes from the stream's content light level, else from the mastering display's peak, else 1000 nits is assumed.

### HDR output

On a monitor that Windows has switched to HDR mode, you can show HDR video as HDR instead of tone mapping it. This is an option of the Direct3D11 renderer:

```csharp
var options = new Direct3D11PresentationOptions { HdrOutput = true };
var platform = new WindowsDirect3D11PlatformFactory(options);
```

With it on, the primary window's swap chain switches to FP16 scRGB while hardware-decoded HDR10 or HLG video plays on a monitor with HDR on, and back to SDR otherwise. SDR layers (CD+G, subtitles, backgrounds) are shown at the system's SDR white level.

HDR output stays off, and the video is tone mapped as usual, when:

- the surface is a secondary window, a WPF-composited surface or a shared GPU image (Avalonia);
- the video is SDR, or the monitor is not in HDR mode;
- the video is software decoded.

The decision is made by <xref:FatzMedia.Video.Core.Video.Hdr.HdrOutputPolicy>, which has no graphics API in it. `Choose` takes whether HDR output is on, the video's <xref:FatzMedia.Video.Core.Graphics.HdrTransferFunction> (`Pq` or `Hlg`; none for SDR video) and what the monitor reports as <xref:FatzMedia.Video.Core.Video.Hdr.HdrDisplayInfo> (HDR mode on, peak nits, SDR white nits). It returns an <xref:FatzMedia.Video.Core.Video.Hdr.HdrOutputDecision>: an <xref:FatzMedia.Video.Core.Video.Hdr.HdrOutputMode> (`Sdr` or `ScRgb`), the display peak the video is mapped to, the SDR white level for the SDR layers and the reason text that is logged. A monitor that reports no peak is assumed to peak at 1000 nits. When the output switches to HDR, the swap chain also gets HDR10 static metadata (<xref:FatzMedia.Video.Core.Video.Hdr.Hdr10MetadataValues>), built from the peak the video is mapped to.

The renderer logs each change once in the `D3D11.HdrOutput` category, with the reason, for example `scRGB (the monitor is in HDR mode (peak 1000 nits, SDR white 80 nits)).` or `SDR (the monitor is not in HDR mode).` A failure to switch is logged as a warning and playback continues in SDR.
