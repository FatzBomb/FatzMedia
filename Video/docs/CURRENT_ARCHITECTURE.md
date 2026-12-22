# Current Architecture

## Projects

- `FatzMedia.Video`: OS- and UI-agnostic Core media-control engine (`net10.0`), including the FatzAudio
  audio engine (`FatzMedia.Audio` from `Audio\` of this repo, by project reference; 037A).
- `FatzMedia.Video.Direct3D11`: Direct3D 11 renderer backend and subtitle rasterizer.
- `FatzMedia.Video.Software`: portable deterministic software renderer — in-memory premultiplied BGRA8 composition, no GPU or window (`net10.0`, references Core and Rendering.Text).
- `FatzMedia.Video.Text`: SkiaSharp subtitle and karaoke rasterizer (`SkiaSubtitleRasterizer`, a port of the Direct3D11 DirectWrite one) used by the Software and Vulkan renderers (`net10.0`, references Core only; SkiaSharp 3.119.4, matching Avalonia 12.1.4).
- `FatzMedia.Video.Windows`: Windows platform composition, native integration, and hardware-decode policy.
- `FatzMedia.Video.Windows.Direct3D11`: optional convenience bundle pairing Windows services with the current renderer.
- `FatzMedia.Video.Wpf`: strict WPF adapter and controls; receives a platform/renderer factory from its host.
- `FatzMedia.Video.Sample.Player`: WPF validation host. The Avalonia and WinForms test players
  (`.Player.Avalonia`, `.Player.WinForms`) bind the same view model,
  `FatzMedia.Video.Sample.Player.Shared` (`net10.0`, Core only; Stage 044A).

UI adapters, renderer backends, and platform services are separate projects using the same
package pattern. Status as of 2026-10-16:

- UI adapters: `FatzMedia.Video.Avalonia` (composited frame-sink, preview) and
  `FatzMedia.Video.WinForms` (HWND) implemented; `FatzMedia.Video.WinUI` planned.
- Renderer backends: `FatzMedia.Video.Vulkan` (headless offscreen preview,
  frame-sink and shared-image surfaces, any number of them) implemented; `Rendering.OpenGL` and `Rendering.Metal` planned.
- Platform services: `FatzMedia.Video.Linux` (baseline) implemented;
  `FatzMedia.Video.MacOS` planned.

See
`roadmap/complete/024A_COMPLETED_SoftwareRenderer.md`,
`roadmap/active/026A_ACTIVE_CrossPlatformRendererBackends.md`,
`roadmap/active/026B_ACTIVE_CrossPlatformPlatformServices.md`, and
`roadmap/active/027A_ACTIVE_UiAdapterImplementations.md`.

## Platform Composition

`PlayerCore` receives an `IPlatformFactory`, which selects the
native media-engine services for the current operating system. Core owns session
lifecycle and Core-service composition through `PlayerServiceProvider`; an OS
package owns native-library loading, platform-specific registrations through
`IPlatformServices`, and the concrete factory.
`WindowsPlatformFactory` now lives in `FatzMedia.Video.Windows`.
Windows accesses Core only through public platform contracts.

Renderer selection is independent of operating-system selection. The Player host
currently injects `WindowsDirect3D11PlatformFactory` from the thin
Windows+Direct3D11 integration bundle. `FatzMedia.Video.Windows` references
Core only, and the WPF adapter contains no renderer types. Hosts can inject another
`IMediaPresentationCoordinatorFactory` — including the portable software renderer's
`SoftwarePresentationCoordinatorFactory` — without changing WPF, Core playback, or the
Windows native-service layer.

### Renderer Configuration

`MediaPlayerConfiguration` contains renderer-neutral session policy. It does not select
a concrete rendering backend and contains no DXGI swap-chain mode. The host selects a
renderer by injecting its factory. Direct3D11-specific creation policy lives in
`Direct3D11PresentationOptions`, supplied to `Direct3D11PresentationCoordinatorFactory`
or the `WindowsDirect3D11PlatformFactory` convenience bundle. Its native
swap-chain present mode defaults to VSync; Immediate remains an explicit diagnostic mode.

### Software Renderer (Stage 024A)

`FatzMedia.Video.Software` is a portable, deterministic renderer
package (`net10.0`) that references Core and `FatzMedia.Video.Text` and implements the same public
`IMediaRendererBackend` / `IMediaPresentationCoordinatorFactory` seams as Direct3D11.
Hosts opt in by injecting `SoftwarePresentationCoordinatorFactory`, which supplies
Core's `MediaPresentationCoordinator` with the internal `SoftwareRendererBackend`, a
`SkiaSubtitleRasterizer` (`FatzMedia.Video.Text`, also used by Vulkan) styled by
the configuration's `SubtitleStyle` and `KaraokeStyle`, and
`SystemPrecisionWaiterFactory`. No Core, Windows, or WPF selection logic changes.

**Output contract** — `SoftwareCompositionRenderer.Render(MediaCompositionFrame, width,
height)` returns an immutable `SoftwareRenderOutput` with a typed
`SoftwareRenderStatus` (`Rendered`, `UnsupportedFrame`, `InvalidFrame`). Successful
output is premultiplied BGRA8 with tightly packed rows (`stride = width * 4`); the same
frame and size always produce byte-identical pixels. Deterministic rules:

- **Clear modes** — `Black`, `Transparent`, and `ConfiguredColor` from `ClearMode` /
  `ClearArgb`; `PreservePrevious` clears to transparent because rendering is stateless.
- **Software BGRA background** — `BackgroundBgra` / `BackgroundWidth` /
  `BackgroundHeight` / `BackgroundStride` stretched by `EffectiveBackgroundStretchMode`
  (`Original`, `UniformFit`, `Fill`, `UniformToFill`; `Auto` resolves through the
  effective-mode property). Scaling uses nearest-neighbor sampling at destination pixel
  centers, and destination edges round half-away-from-zero (Core `NearestSampledPlacement`,
  shared with the Vulkan renderer).
- **Wash** — `WashArgb` straight-alpha blended over the background.
- **CDG overlay** — index-based transparency: `CdgRenderSnapshot.BackgroundColorIndex`
  is skipped and every other palette entry is forced opaque, matching the Direct3D11
  shader. The snapshot is composited with `UniformFit`.
- **Pre-rasterized subtitles** — `SubtitleBgra` placed via `SubtitleCanvas*` (canvas
  mapping through `ViewportGeometry.MapCanvasRegionToViewport`) or `UniformFit` when no
  canvas is set; premultiplied blend.
- **Layer order** — clear, background, wash, CDG, subtitles.
- **Unsupported inputs** — frames requesting native or retained backgrounds
  (`BackgroundNativeResource`, `UseRetainedBackground`) return `UnsupportedFrame`;
  invalid frames (non-positive output size, bad background/subtitle buffers or stride,
  malformed CDG snapshot, oversized buffer) return `InvalidFrame`; neither throws.
- **Backend** — the internal `SoftwareRendererBackend` accepts one
  `ManagedBgraFrameSink` presentation surface per surface id (the primary plus any
  secondary/projector windows, ENG-016), renders each composition once per target at
  that target's pixel size, and publishes it through `IMediaPresentationFrameSink`. With
  a primary attached, a present succeeds only when the primary presented. Native-frame and
  device methods report unsupported without throwing. It retains no presentation
  stretch or background-frame state: effective stretch travels on each composition
  frame, and every render uses only the frame supplied by Core.

## Ownership

Renderer fallback (Stage 036A): Direct3D11 tries the GPU, then WARP, inside its own device
creation. Across renderers, Core's `FallbackPresentationCoordinatorFactory` uses the first
candidate whose `IMediaPresentationAvailabilityProbe` reports it available (for example
Direct3D11, then the software renderer), once, at first use; the probe result says what the
host must pair with it (`RequiresFrameSinkSurface`, `RequiresSoftwareDecoding`). The host
composes the chain and builds surfaces and decoding to match; Core does not switch renderers
mid-session.

Core owns playback, commands, media state, sidecar detection, background image/video lifecycle, Cdg state, wash, `MediaPresentationCoordinator`, retained composition planning, target lifecycle policy, renderer-neutral configuration, and platform/renderer contracts. The Direct3D11 renderer owns its native device, GPU resources, renderer-specific options, swap chains, DirectComposition implementation, subtitle rasterization, and final GPU execution. The Software renderer owns deterministic in-memory composition of software-backed layers and its managed frame-sink targets.

Adapters own only framework interop: control lifecycle, native surface creation, DPI/size, visibility, focus/input bridge, and framework-specific source conversion helpers.

Adapters must not own renderer selection, layer roles, frame processing, Cdg invalidation, background/video presentation, compositor timing, swap-chain policy, or final present logic.

### WPF Presentation Modes

`WpfPresentationMode.NativeHwndOverlay` remains the default and fastest path. It uses the
existing child HWND plus transparent overlay-window strategy. `WpfComposited` is an
explicit WPF-only alternative: Direct3D11 renders the same final Core composition into
an offscreen target, reads BGRA pixels back through `IMediaPresentationFrameSink`, and
the WPF adapter copies the completed frame into a `WriteableBitmap`. This avoids HWND
airspace limitations but introduces synchronous GPU-readback cost.

The mode is selected before media is loaded and applies to the whole player session.
Other UI adapters should use their best framework-native presentation path and only add
an equivalent choice when their framework has a comparable limitation.

If a WPF binding or imperative setter requests another presentation mode while media
is open, the three WPF surfaces keep the applied mode without throwing or rebuilding
their hosts. WPF retains the requested base value and the surface re-coerces it when
the session closes or the lightweight player is released, applying the deferred mode
only after the creation-time constraint is no longer active. In-place media
replacement keeps the same session open, so it deliberately preserves the applied
mode and carries the latest deferred request to the next true close/release boundary.
This is pinned by an STA WPF dependency-property regression test using a fake Core
platform factory; no native media or window handle is required.

`BackgroundSurface` and `KaraokeSurface` live in every UI adapter (WPF, Avalonia and WinForms
since Stage 046A slice 2) and own their sessions after the host supplies an
`IPlatformFactory`, matching the existing WPF `Player` construction contract. The
former is restricted to color/image/silent looping video backgrounds (a `MediaPlayerMode.Background`
player, no audio engine); the latter is restricted to CDG and MIDI/KAR on an opaque 4:3 canvas.
Their rules are Core's `LightweightPlayerPolicy` and `LightweightPlayerController` (see
"Adapter Parity").

Managed frame sinks are registered through opaque, non-reused tokens rather than raw
managed object handles. A token remains resolvable until its owner detaches the surface
and disposes the token handle. Managed readback failures participate in the same
`D3D11.DeviceLost` recovery path as swap-chain failures. Primary backend recreation keeps
secondary HWND resources alive; they are suspended while the no-mixed-target managed
mode is active and resume when a native primary returns. Offscreen secondaries (Stage 027A
slice 5: a managed frame sink or shared textures per secondary surface, target ids
`offscreen-secondary:<id>`) are presented beside any primary, or without one.

## Runtime Flow

1. Host places a framework control, such as WPF `MediaSurface`.
2. Adapter creates or discovers a framework/native presentation surface.
3. Adapter passes a neutral `MediaPresentationSurfaceDescriptor` to Core.
4. Core's `MediaPresentationCoordinator` owns surface lifecycle, frame routing, pacing, retained-layer intent, and recovery policy.
5. The selected renderer backend executes Core's composition plan in background/base,
   wash, CDG, and subtitle draw order.
6. The renderer presents that frame to all active targets.

## Native Presentation Surfaces

`MediaPresentationSurfaceDescriptor` carries an immutable
`MediaNativeSurfaceDescriptor` rather than a closed platform enum or one raw pointer.
The native payload uses stable extensible surface/handle IDs and supports multiple
named handles for contracts such as Win32 HWND, X11 display/window, Wayland
display/surface, AppKit view, and Android native window.

Native handles are borrowed. The adapter/platform owns their lifetime; Core and the
renderer must not close, release, retain, or destroy them. They remain valid from a
successful attach until detach or replacement for the same surface ID. Core validates
neutral descriptor invariants, while the selected renderer validates the concrete
surface type it supports. Direct3D11 currently accepts `win32-hwnd` and consumes the
named `window` handle.

## Video/Audio Demux Ownership

- Main video decoding owns the Core-managed video demux cursor used for video seek, buffering, and proactive loop pre-seek.
- `VideoAudioEngine` opens an independent FFmpeg cursor for the same source. This preserves codec priming/preroll semantics; routing initial audio packets through the video cursor caused a persistent startup offset with AV1 + E-AC-3 until the first seek.
- Coordinated seek still repositions both cursors to the same target before video warm-up and audio resume.
- Seek-bar drags are bracketed by `BeginScrub`/`EndScrub` (035A): playback carries on, and `MediaControls` ignores a scrub seek that repeats the previous one (the release seek at the last drag position), and `SeekPump` (the latest-wins seek worker, 015A slice 2; CD+G shares it since ENG-013) settles an active scrub on the frame its last preview showed. A video `Play` that arrives while a seek is queued or settling is applied by the settle, which resumes from the target.
- Audio-backed gapless looping remains independent: video pre-seeks its cursor while `VideoAudioEngine` wraps its own decoder without stopping its audio output.

## Native Video Frames And Hardware Decode

- Core exposes producer-owned `NativeVideoDeviceResource` and `NativeVideoFrameResource` descriptors. Renderers may use the handles while Core retains the cloned FFmpeg frame, but never release or retain them independently.
- `IVideoHardwareAccelerationServices` supplies platform FFmpeg device preference, pixel-format preference, native device/frame extraction, and device-health checks.
- Core `VideoDecoder` owns codec selection, decode queues, cloned-frame lifetime, software transfer fallback, seeking, and recovery policy. It contains no D3D11/DXVA device constants or D3D11 FFmpeg-structure parsing.
- Windows currently supplies D3D11VA, D3D12VA, and DXVA2 preference; only D3D11 frames are exported for zero-copy presentation, while other hardware outputs transfer through Core's software frame path.
- The Direct3D11 renderer draws D3D11 frames into whichever target is active: swap chains,
  DirectComposition, the managed frame sink (one readback) and the shared textures of the
  Avalonia surface (a GPU copy, no readback; Stage 045A). On a decoder's first frame the
  renderer adopts its device (unless that device was removed by a GPU reset) and Core
  re-attaches every surface, so shared textures are re-exported on that device. The host pairs decoding with the renderer. The Avalonia player,
  for example, decodes with D3D11VA for Direct3D11 on a GPU, and in software on WARP and for
  the software renderer, which takes no hardware frames.
- A renderer that refuses a hardware frame at run time (`EnsureNativeFrameDevice` false: a
  failed adoption, a device without a video processor, a frame from another device) while a
  surface is attached and no device recovery runs asks the decoder to continue in software
  through the frame's `NativeVideoFrameResource.DecodeFallback` token (ENG-037). `VideoPipeline`
  switches on its decoder recovery worker, never on the presentation path, at the current
  position and transport state (a paused first frame is shown instead of black), and keeps
  that media in software: no hardware re-probe until the next open. A decoder whose device is
  lost is left to the device-loss recovery below.
- A renderer may instead decode on its own device (Stage 045A slice 2):
  - The renderer backend implements the optional `IMediaRendererVideoDecodeDevice`. The
    coordinator attaches it to the engine through the internal `IRendererVideoDecodeAttachment`
    (implemented by `PipelineMediaEngine`), and every decoder of the player then takes its FFmpeg
    device context from the renderer (`RendererVideoDecodeServices` wraps the platform's
    services; decoders and pipelines take it directly).
  - Only the renderer's device type is offered, or none when its device cannot decode, so such
    a renderer never receives frames on a device it cannot draw.
  - The Vulkan renderer does this with FFmpeg Vulkan Video, on Linux and Windows alike. It
    creates its device with a decode queue when the GPU has one and fills FFmpeg's
    `AVVulkanDeviceContext` (`VulkanSharedDevice`: reference counted, one queue lock for both).
    It converts NV12/P010 frames (with HDR10/HLG tone mapping) on the GPU into a BGRA video layer
    that it composes like a software frame.
  - Linux keeps software-only platform decode services: the Vulkan renderer is its hardware
    path.

## HDR Video (Stages 038A, 042A)

- Core tone maps HDR10 (PQ) and HLG to SDR (BT.2390, SDR white 203 nits): on the CPU for
  software frames and every renderer, or, for hardware-decoded D3D11 frames, in the Direct3D11
  renderer's shader (`D3D11HdrToneMapPresenter`) from the frame's `HdrToneMapRequest`, with a
  CPU fallback the renderer can request (`HdrToneMapFallback`).
- HDR output (042A slice 2, opt-in `Direct3D11PresentationOptions.HdrOutput`): Core owns the
  renderer-neutral decision and math (`Core/Video/Hdr/HdrOutputPolicy`, public as a renderer
  contract). The Direct3D11 renderer owns detection (`Win32MonitorHdr`: `IDXGIOutput6` color
  space and peak, the SDR white level from `DisplayConfigGetDeviceInfo`, cached per window off
  the presentation thread), the per-frame decision for the primary window
  (`D3D11HdrOutputController`) and the swap-chain switch (`ID3D11HdrOutputBackend`: FP16
  `RGB_FULL_G10_NONE_P709` scRGB or `B8G8R8A8` sRGB, on the DirectComposition base chain or the
  native HWND chain). On an scRGB target HDR video is drawn as scRGB at the display's peak and
  SDR layers are linearized at the SDR white level. Secondary windows, offscreen surfaces
  (WPF composited, shared textures/Avalonia), video effects and software-decoded HDR stay SDR;
  any failure falls back to SDR tone mapping with one `D3D11.HdrOutput` diagnostic.

## MIDI Playback

- MIDI files (`.mid`, `.midi`, `.kar`, `.rmi`) play through the FatzAudio engine with pitch, tempo,
  normalization, volume, and loop support. FatzAudio loads SF2, SF3 and DLS soundfonts directly:
  `MediaPlayerConfiguration.MidiSoundfontPath` when set, else the system bank (Windows `gm.dls`, an
  installed `.sf2` on Linux).
- Tracker formats (`.mod`, `.it`, `.s3m`, `.xm`, `.mo3`, `.mtm`, `.umx` and more) are decoded by
  FatzAudio; they are never silence-trimmed (`AudioSourceFiles.IsTrackerFormat`).

## Embedded Subtitles

- The text subtitle tracks of a local video (SRT, ASS/SSA, WebVTT, mov_text, plain text) are
  decoded by `EmbeddedSubtitleDecoder` on its own demuxer. That reads the whole file, so since
  ENG-039 (P5-1) it runs on a background task that `PlaybackCoordinator` starts after the video
  (and its sidecar, if any) opened: the load returns without the tracks.
- The scan is cancellable and generation-checked: every open, close and dispose cancels it, and a
  result that arrives after that is dropped. It runs with the opening player's `DiagnosticRouter`
  owner and without the control queue's execution context.
- When the tracks arrive they join `SubtitleTracks`. The first embedded track is selected, taking
  precedence over an auto-selected sidecar as before, unless the host already chose a track (or
  none) with `SelectSubtitleTrack`. The engine raises `ISubtitleTrackSource.SubtitleTracksChanged`;
  the player forwards it as the public `IPlayerSession.SubtitleTracksChanged` (with the
  current tracks and selection) through the control queue, after `MediaLoaded` and on a
  background thread, and not after a close. `PlayerViewModel` refreshes its subtitle picker on it.
- Network video and archive video have no embedded-subtitle scan.

## MIDI/KAR Karaoke Lyrics

- MIDI lyrics are drawn only by FatzAudio's `LyricSurface` (`FatzAudioEngine.Lyrics`, through `IKaraokeOverlaySource` on the subtitle layer). Core no longer builds lyric cues from MIDI events (the managed `MidiLyricCueBuilder`, `MidiMetadataExtractor` and `IMidiEventReader` seam were removed, 2026-11-12); when the audio engine did not start, MIDI audio does not open and no lyrics are shown. `KaraokeMetadata` stays as the data the Core renderers draw on a lyric intro card.
- Supported formats: `.kar`, `.mid`, `.midi`, `.rmi`. Lyrics load for any of these when the file contains lyric or karaoke text markers.
- Soft Karaoke (`/` newline, `\` clear screen), Tune1000 (`\r` line feed, `\n` new paragraph), and Solton (`<` line prefix) display controls are honored.
- Syllable-level timing is preserved through the subtitle pipeline as `KaraokeCueTiming` metadata on `SubtitleCue`. The renderer uses absolute MIDI marker timestamps for wipe highlighting, independent of scroll animation timing.
- MIDI markers are shifted 400ms earlier so syllable wipe highlighting leads the corresponding note, giving the singer visual preparation similar to CDG timing.
- `ShowMidiLyrics` (default `true`) is kept on the API but no longer changes anything: the managed MIDI lyric track it toggled was removed, and FatzAudio always draws the lyrics. Exposed on `IPlayerSession` and `PlayerCore`; the Player host always sets it to `true` (the former host checkbox was removed in Stage 030A).
- MIDI/KAR image/video sidecar rendering is supported, including archive KAR+background combinations.

### Karaoke Text Style

- `KaraokeTextStyle` (in `MediaPlayerConfiguration.KaraokeStyle`) provides independent font, color, outline, and shadow settings for karaoke lyrics, separate from `SubtitleTextStyle`.
- Base (unsung) and wipe (sung) colors, outlines, widths, and shadows are independently configurable.
- `FontSize` default is 72 (changed from 52).
- `LineTransitionMilliseconds` (default 1000ms) controls page/fade scheduling duration. Set to 0 to disable animation.
- `WipeTransitionMilliseconds` (default 600ms) controls per-syllable wipe transition duration, constrained by the gap to the next marker. The actual duration is the minimum of the configured value and 80% of the inter-marker gap. Gaps below 150ms snap to instant cut.
- `NextLineOpacity` (default 0.65) controls the opacity of upcoming lines.

### Karaoke Metadata Presentation

- `KaraokeMetadata` is attached to each `KaraokeCueTiming` and rendered as centered smoked-glass intro/end cards, or as split top/bottom bands when the first presentation occurs before 8 seconds.
- **Split metadata bands**: A translucent dark band at the top (~17% height) shows title and artist/year; a bottom band (~16% height) shows length, key, tempo, time signature, and copyright. Used when the first lyric or countdown presentation occurs within the first 8 seconds, keeping metadata visible without blocking the lyric area.
- **Centered card**: A smoked-glass rounded panel centered on screen showing title, artist, writer/lyricist credits, year, length, key, tempo, time signature, additional info, and copyright. Used when lyrics start later.
- Intro metadata begins fading in at 1 second and clears before the first lyric/countdown as timing permits. Fallback metadata (filename-derived) has no end card.
- End card appears after the final lyric fades out when embedded metadata exists and sufficient duration remains (minimum 3-second window after lyric fade). Renders centered card with track details.

### Countdown Arrows

- When the gap from the previous line's last syllable to the next line's first syllable exceeds 6 seconds, the upcoming line shows four countdown arrows above it.
- Arrows transition from red to green one per second. During the final second before the lyric, all four green arrows fade out.
- The four arrows use a separate smaller DirectWrite layout and are positioned above the lyric line. They are not lyric text.

### Karaoke Scrolling Behavior

- Up to five lines are displayed: two previous, active centered, two upcoming.
- Non-active lines fade based on distance from the active line using a Direct2D group-opacity layer. The layer applies opacity after text, wipe, outline, and shadow composition, preserving original RGB values while exposing the background through alpha.
- Non-active lines also scale by distance from center: active line at 1.0, immediately adjacent at 0.8, and outer lines at 0.6. Scaling interpolates smoothly during scroll transitions.
- Normal scroll duration is always 1500ms. When the gap to the next line's first syllable or countdown is sufficient, the scroll ends exactly at that presentation boundary. When the gap is tight, the full 1500ms scroll window is centered over the available gap, allowing overlap with outgoing highlighting and incoming presentation. Position and opacity use SmoothStep easing throughout the scroll.
- Page changes (clear-screen / new-paragraph transitions): the outgoing page fades out and the incoming page fades in. Each fade takes up to 1 second with cubic easing (out: cubic ease-in; in: cubic ease-in-out). When room allows, the outgoing page holds (up to 2s) then fades out before the incoming page fades in (sequential). When the gap is tight, outgoing fade-out and incoming fade-in crossfade, including sub-second gaps. The incoming page may also apply a zoom effect (1.5x scaling at start shrinking to 1.0x).
- The first page fade-in completes by the time the first lyric is ready (allowing for countdown lead or a 1-second preview window). Fade-in starts at most 1 second before that completion time. With a very short lead-in, fading starts at playback time zero.
- Syllable wipe highlighting uses absolute MIDI marker timestamps (shifted 400ms earlier). Active syllable wipe transitions default to 600ms and are constrained by the inter-marker gap — the actual duration is min(configured, 80% gap-to-next). Wipe rendering uses a two-pass approach: fully-highlighted preceding syllables at full wipe color, plus a transitioning region that interpolates directly from base to wipe color per-channel, avoiding alpha-compositing artifacts.
- End-lyric fade: lyrics begin fading 5 seconds after the last syllable, or during the final second when the media ends sooner, and complete over at most 1 second. After lyric fade, the end metadata card appears when at least a 3-second card window remains.

### Karaoke Rendering

- Karaoke text is rasterized into a cropped bitmap covering only the visible text area, not a full 1920x1080 buffer. When metadata cards or split bands are active, a full-canvas bitmap is used instead. Crop position within the logical canvas travels as composition metadata.
- The D3D11 compositor maps the cropped texture through `ViewportGeometry.MapCanvasRegionToViewport`, preserving 16:9 aspect ratio at any window size.
- The subtitle presentation loop runs at 75 Hz while progress revisions are quantized at 60 Hz. It only presents when subtitle text, wipe progress, scroll position, fade state, metadata opacity, countdown state, or end-lyric fade actually changes; no-op frames are skipped.
- Backward seeks immediately recalculate active cue, syllable highlighting/wipe, scroll position, page fade/scale state, metadata opacity, countdown state, and end-lyric fade state.
- Progress revision hashing now includes syllable wipe fraction, countdown revision, intro/end metadata opacity, end-lyric opacity, media-end state, and lyric-fade-end state to ensure no stale frame is skipped.

## Display Refresh Rate

Video presentation timing resolves the display rate in this order (Stage 017A): the host's
`SetDisplayRefreshRate`, then the renderer's `IMediaRendererBackend.GetSurfaceRefreshRateHz`
for the primary surface (Direct3D11 reads the window's monitor from `QueryDisplayConfig`,
cached and refreshed off the presentation thread), then the platform's
`IVideoPipelinePlatformServices` rate (DWM's global composition rate on Windows, a
configured rate on Linux), then 60 Hz. `MediaPresentationCoordinator` hands the video
pipeline the primary surface's rate through the internal `IRendererRefreshRateSink`.

## Device-Lost Recovery

The Direct3D11 renderer and Core video pipeline detect and recover their independently owned D3D11 devices (Stages 005A/005B/005C); adapters are never involved.

- The Direct3D11 backend classifies presentation-device removal/reset conditions. Windows hardware-decode services independently query the FFmpeg-owned D3D11 device.
- Two independent recovery orchestrators match the two independently owned devices: Core `MediaPresentationCoordinator` drives backend teardown/rebuild through `IMediaRendererBackend`; Core `VideoPipeline` performs runtime software-decode fallback with background hardware re-probe/restore while audio and CDG keep running (no re-probe for network sources or media whose hardware frames the renderer refused). The device-loss swap and the startup software fallback share `VideoPipeline.TryReplaceDecoder`.
- Diagnostic categories follow a fixed naming convention: `"D3D11.DeviceLost"` (presentation) and `"Decoder.DeviceLost"` (decode), raised at Error on loss and Info on successful recovery, with a `.RecoveryFailed` suffix for the terminal diagnostic after bounded retries are exhausted.
- Both recovery paths reuse existing rebuild machinery (the proven surface-recreate and seek stop-reposition-restart sequences) — no new swap-chain, compositor, or renderer abstraction was introduced.

## Media-Loop Pacing (Stage 016B)

Core owns all media-loop deadline management through `MediaLoopPacer` in `Core.Threading`:

- **Fixed-cadence pacing** (`WaitNext`) — accumulates a fixed interval after each prior deadline; the remaining wait shrinks by the actual work time spent, so a loop that finishes early waits longer and vice versa.
- **Media-clock-derived pacing** (`WaitFor`) — waits a relative duration and resets the fixed-cadence accumulator afterward, for intervals that change every iteration (e.g. source-frame video cadence).
- **Lateness resynchronization** — when work has already passed the deadline, the cadence resets to `now` instead of issuing catch-up ticks that would cascade into unnecessary frame drops.
- **Optional late yield** — a short `lateYield` parameter prevents a persistently late loop from spinning; the platform waiter still respects cancellation.

Platform packages supply only the cancellable native wait primitive through `IPrecisionWaiter` / `IPrecisionWaiterFactory`:

- `WindowsPrecisionWaiter` — Windows high-resolution waitable timer (`CREATE_WAITABLE_TIMER_HIGH_RESOLUTION`, Windows 10 1803+), transparent fallback to `WaitHandle.WaitOne`.
- `SystemPrecisionWaiter` — portable fallback using `WaitHandle.WaitOne`.

All three presentation/render loops use `MediaLoopPacer`:
- Primary video presentation loop (`VideoPipeline`)
- Background video presentation loop (`PipelineMediaEngine`)
- Core CDG/subtitle presentation loop (`MediaPresentationCoordinator`)

Tests are deterministic via `TimeProvider` injection with a `ManualTimeProvider` that advances on each wait.

## Audio Output Devices (Stages 006A-006C, 037A)

- **Latency:** the FatzAudio clock already includes the device buffer, so positions need no
  latency correction.
- **Events:** the FatzAudio engine watches the device list once a second while anyone listens and
  takes FatzAudio's notice that it moved the output (`FatzAudioDeviceEvents`); each change is
  reported once. `PlayerServiceProvider` registers `AudioEngineDeviceMonitor` over the engine's
  `IAudioDeviceChangeSource`, which feeds `AudioDeviceChanged` on `IPlayerSession`.
  `DeviceRemoved` is raised only for the device the player plays on.
- Policy is **diagnostic-only**: no `Stop`, `Close`, `Load`, `Seek`, or `Play` is triggered by
  device-change notifications. FatzAudio moves the output itself (to the default when the device
  it plays on goes away); Core only raises diagnostics and the public event.
- **Selection:** `FatzAudioOutputDevices.Enumerate()` lists `AudioOutputDeviceInfo(Id, Name, IsPrimary)`
  (the default first). `MediaPlayerConfiguration.AudioOutputDeviceId` (id or name) picks one;
  `null` follows the system default. `AudioOutputFallbackMode`: `FallbackToPrimary` (default) plays
  on the default when the device is missing, `NoFallback` fails the engine's start. Creation-time
  choice; a device change needs a new player or `Reset`.
- **No fallback at run time:** with `NoFallback` and a chosen device, FatzAudio opens the output with
  `OutputOptions.NoFallback` (`FA_DEVICE_NO_FALLBACK`): when the device goes away (or the backend moves the
  stream) the output goes silent at once, is closed and stopped, and is never reopened on the default. The engine
  then stops the song, refuses `Play` for good and reports `Unrecoverable` (no `ChosenDeviceReturn`, so no move
  back either). This is the one case where the audio engine itself stops playback on a device change.
- **Return (ENG-065, `FallbackToPrimary` only):** a chosen device that goes away moves the output to the default as soon as the device
  list shows it gone, and back (`fa_device_move`, .NET `OutputDevice.MoveTo`) when it returns, however much later;
  a change of the Windows default by the user while it is away (more than 3 s after the loss, so not Windows
  replacing a lost default) stops the wait. The pure rule is `ChosenDeviceReturn`; each step is logged at Info.

## Per-Load Effect Reset

`MediaPlayerConfiguration.ResetPitchOnMediaLoad` and
`ResetTempoOnMediaLoad` independently opt into returning pitch to `0` and tempo to
`100` after each successful load. Both default to `false`. Resets run after the new
active audio/clock engine is refreshed and before `MediaLoaded` or autoplay;
`PitchChanged` / `TempoChanged` carry `MediaChangeReason.LoadReset` only when the
value actually changes. Normal setter changes carry `MediaChangeReason.User`.

`MediaChangeReason` (`User`/`LoadReset`) rides on `MediaValueChangedEventArgs<T>`,
which gained an additive `Reason` property and a three-argument constructor
overload; the existing two-argument constructor is preserved, so both source and
binary compatibility hold for existing construction sites. The
`MediaPlayerConfiguration` record struct gains two `init` properties
(source-compatible; binary/ABI-relevant pre-1.0 because the struct layout grows).

Stage 030A (2026-08-10) additionally exposed both options as runtime
`IPlayerSession` properties — `PlayerCore.LoadBehavior.cs` (new
partial) forwards them to mutable `MediaFile.ResetPitchOnMediaLoad` /
`ResetTempoOnMediaLoad` options applied by `MediaFile.LoadCore` at each load —
so hosts can toggle the resets live; the config flags seed the initial values.

Implemented and closed 2026-08-08 (Release 0 warnings/errors, 397 tests, strict
review no blockers; manual Player reset smoke passed with both startup flags —
Core pitch/tempo reset to 0/100 and both WPF sliders visibly synchronized). See
`roadmap/complete/029B_COMPLETED_LoadResetPitchTempoOptions.md`.

## Control And Completion Serialization

Public load, play, pause, stop, seek, close, and reset operations are admitted through
one `PlayerOperationQueue`. Natural-end handling uses that same queue rather
than restarting the engine directly from an audio-engine/pipeline callback: end detection is
queued first, host `MediaEnded` delivery is ordered next, and loop completion is
queued afterward. `MediaControls` carries a transport-generation token so a Play,
Pause, Stop, or Seek that wins the race invalidates stale end work before it can
restart playback. This preserves the Stage 029A `MediaEnded` → `MediaLooped` ordering
while allowing a host's `MediaEnded` handler to cancel a pending loop with Stop.

`Dispose` shares the same lifecycle admission gate: it waits behind admitted work,
runs teardown in an exclusive queue turn, drains terminal event deliveries, closes the
old queue, and then publishes disposed state. Synchronous disposal from inside a
serialized control callback is rejected because it cannot safely wait for its own
active queue turn.

ENG-024 (2026-10-24) narrowed the admission gate to taking a place in the queue: a
synchronous call takes its exclusive turn under the gate and waits for it outside, so
the `Async` methods never block behind a long synchronous call, `Reset` or `Dispose`.
`Reset` and `Dispose` are serialized by their own lifecycle lock, cancel loads (a
player-lifetime `CancellationTokenSource`, which `MediaOpenCancellation` carries to the
engine's open so network retry delays end at once), and wait for their turn with a
bound: `Dispose` 2 s, then it releases the surfaces and leaves the teardown to the
queue; `Reset` 5 s, then it returns `false` with nothing changed. "Inside an operation"
is a per-operation scope (bound to the worker thread for synchronous operations) that
ends when the operation returns, and every host event is raised through
`HostEventDispatcher` in a handler scope bound to its thread, so work a handler hands
elsewhere is serialized like any other caller.

Video/CDG seeks retain latest-wins settle signaling. After a successful seek, the
player also checks the current engine position through near-exact equality; an
already-settled/no-op seek therefore raises `SeekCompleted` without requiring a new
decoder/CDG event. Real moves still complete from `IVideoEngine.PositionChanged` or
`ICdgEngine.FrameInvalidated` through the wider 250 ms settle tolerance. Separating
the two tolerances prevents a small asynchronous video seek from completing against
its stale pre-seek position. Stop, natural end, close, reset, and failed seek clear
pending completion state so stale signals cannot complete an obsolete request.

## Diagnostic Ownership (ENG-025, ENG-036)

Components raise host-routable diagnostics through `DiagnosticRouter`; each
`PlayerCore` reports a diagnostic on `MediaDiagnostic` only if it owns it or if it
is process-wide (no owner). Engine code is owned implicitly: a player enters
`DiagnosticRouter.EnterOwner(this)` (an `AsyncLocal`) while it builds and drives its engine, so
the owner flows to the threads and tasks it starts; work that drops the execution context
re-enters the owner it captured. Adapter and host code raises outside the engine (on a UI
thread, with no owner), so it names the session instead with
`DiagnosticRouter.Raise(IPlayerSession? owner, ...)`; the Avalonia `MediaSurface` and its
shared-image path do this for the session they are attached to. Native loading and other
process-wide work raise without an owner and reach every player. Diagnostics are delivered on
each player's serial host-event dispatcher.

## WPF Surface AutoHide (Stage 029C)

Closed 2026-08-08 — Release 0 warnings/errors, 406 tests, format/Core/WPF/parity
gates, Core and WPF nupkg/snupkg packs, WPF specialist and final diff review no
blockers, and the manual Player AutoHide smoke passed (visual↔audio-only,
video/CDG replacement, default behavior, background/transparency semantics,
public `IsContentVisible`/`ContentVisibilityChanged` behavior). See
`roadmap/complete/029C_COMPLETED_EventDrivenWpfAutoHide.md`.

Stage 029C gives the Stage 028A WPF surfaces an event-driven visibility policy
decided by the Stage 029A session lifecycle plus `PresentationFramePresented` as
the positive proof of visual output — never file extensions or content flags:

- Additive Core capability: `IPlayerSession.HasVisualContent` — true when
  the loaded media's content role includes a visual main (`Video`, `Cdg`,
  `Image`, or `Subtitle`) or when a resolved composition background is present
  (`PlayerCore`: content flags OR `_mediaEngine.Background != null`).
  It arms hidden targets so presentation can restart; it never makes a show
  decision by itself.
- `MediaSurface.AutoHide` dependency property, default `true` (standard media-player behavior).
  It governs only the internal native/composited presentation host and never writes
  the outer control's `Visibility`, background, or transparency, keeping the control
  laid out so new frames can
  still arrive while content is hidden. When `false`, current behavior is preserved
  exactly. `BackgroundSurface` / `KaraokeSurface`
  forward the same `AutoHide`, `IsContentVisible`, and `ContentVisibilityChanged`
  surface for their inner media layer; their solid-color / canvas fallbacks are
  independent of inner-media AutoHide.
- Internal pure `SurfaceAutoHidePolicy` (`Idle → PendingShow → Shown → Hidden`),
  since Stage 046A in Core (`FatzMedia.Video/Api/SurfaceAutoHidePolicy.cs`) behind the
  public `MediaSurfaceContentTracker` that every adapter uses (see "Adapter Parity" below);
  originally consumed by the WPF `MediaSurface` (the `MediaSurface.AutoHide.cs` partial) with marshaled,
  coalesced dispatcher transitions. Load only arms `PendingShow`; the surface
  shows on the first presented frame. Explicit stop/close/failure hide; pause
  stays shown; non-loop natural end hides; looping stays shown.
- **Pre-`MediaLoaded` frame latch/replay (static images)** — the present fires
  from Core's native present/render thread and `MediaLoaded` from the control
  pipeline, marshaled separately, and a static image may present exactly one
  frame. The adapter latches "a frame was presented" in an interlocked flag and,
  when the queued `MediaLoaded` transition re-arms, replays that proof to go
  straight to `Shown` without waiting for another present. The latch is cleared
  on session change, hide transitions, and non-loop natural end, so it cannot
  resurrect a stale show.
- **Replacement contract (corrected)** — WPF-only signals cannot distinguish an
  explicit `Stop` from the internal stop a replacement performs (both raise
  `MediaStopped`), so a transient hide during a slow replacement is allowed. The
  guarantees are only that the newest `MediaLoaded` re-arms, the first presented
  frame of the new content shows, and the surface is never stuck hidden. No
  no-flicker guarantee is made. A session-generation check plus the
  `HasVisualContent` snapshot filter stale replacement frames: a present from a
  replaced item (visual-capability flag 0 or old generation) cannot reveal a new
  audio-only session.
- The Wpf project exposes the internal policy via
  `InternalsVisibleTo("FatzMedia.Video.Tests")`; the Tests project added a
  Wpf reference and `SurfaceAutoHidePolicyTests` covers the policy
  deterministically. The `scripts/check-core-boundary.ps1` allow-list was updated
  for the new references. The Player host enables AutoHide by default and exposes
  `--no-auto-hide` for validation of the manual-control opt-out.

## Adapter Parity (Stage 046A, slices 1 and 2)

Owner direction (2026-10-26): no feature solo for one player or adapter. Logic two adapters
would otherwise copy lives in Core, and the WPF, Avalonia and WinForms adapters bind to it:

- `IPlayerSession.HasPresentation` / `HasPresentationChanged` (default members; false in
  Audio mode, raised by `PlayerCore` on the control queue after the `ModeChanged` of a
  switch into or out of Audio mode). A surface shows its background instead of the last frame
  while it is false (`IsPresentationSuspended` on every `MediaSurface`).
- `MediaSurfaceContentTracker`: the 029C auto-hide rules (latch replay, stale-frame filter
  through `HasVisualContent`, stale stop/end during a replacement ignored) plus the
  has-presentation signal. It applies session events under a `System.Threading.Lock` (the present
  notice on the render thread, without allocating), never calls the session under it, and raises
  `Changed` outside it on the changing thread. Adapters coalesce, marshal, and read
  `ShowsContent` / `IsContentVisible` / `HasPresentation` on the UI thread; `HasPresentation` is
  read live, so a quick Audio -> Full switch never leaves a surface cleared.
- `MediaSurfacePresentationPath` (`None`, `FrameSink`, `SharedGpuImage`, `NativeWindow`; moved
  from the Avalonia adapter) and `MediaSurfacePresentationPathText` (the shared path Info line
  and the Warning raised once per session when `AttachPresentationSurface` returns false).
  ENG-039: `MediaSurfaceBookkeeping` keeps each surface's number, effective-id rule, current
  path/reason and that once-per-session refusal; `LatestFrameMailbox` is the frame sinks'
  latest-frame hand-off (latest wins, two circulating arrays, a spare over twice the need
  dropped, size checked in `long`), each adapter marshalling the publish itself;
  `KaraokeLayout.Fit` and `PresentationPlacement.Center` are the shared 4:3 fit and
  second-screen centring.
- Every `MediaSurface` has `Role`, `SurfaceId`, `EffectiveSurfaceId`, `IsSurfaceAttached`,
  `IsPrimarySurfaceAttached`, `AutoHide` (default true), `IsContentVisible`,
  `ContentVisibilityChanged`, `IsPresentationSuspended`, `PresentationPath`,
  `PresentationPathReason`, `PresentationPathChanged`; only a primary surface forwards
  `VideoDisplayMode`. Every adapter has a `SecondaryPresentationWindow` with `Surface`,
  `IsFullScreen`, `ShowOnScreen(screen, fullScreen, owner)` and F11 / double-click / Escape (WPF
  enumerates monitors itself: `PresentationScreen`).
- The WinForms `MediaSurface` presents through a disabled, hit-transparent child window it can
  hide (input and drops still reach the control); it sends the live-resize hint from the parent
  form's `ResizeBegin` / `ResizeEnd`. The WPF secondary window hosts a `MediaSurface`.
- `scripts/check-presentation-parity.ps1` checks that all three adapters expose these members.

### Slice 2: lightweight controls everywhere, WinForms catch-up

- Core `LightweightPlayerPolicy` (public, pure): the karaoke acceptance rule (CD+G without video,
  or a MIDI file with lyrics), the background rule (image or video, no CD+G or lyrics), each
  kind's configuration (a background is created in `MediaPlayerMode.Background`: no audio output,
  no audio engine, forced loop) and settings, and when an accepted item starts.
- Core `LightweightPlayerController` (public): creates the player on the thread pool once for
  concurrent requests, adopts it on the caller's synchronization context (`PlayerChanged`, so the
  control binds its surface on the UI thread), numbers reloads so a newer source abandons an older
  load after every await, coalesces source changes (`TryQueueReload`), runs the load sequence
  (no sidecars, inspect, close a rejected item, start), and releases (`PlayerChanged`, then a
  blocking dispose). `RunQueuedReloadAsync` runs a queued reload and turns a failure into the
  control's Warning (ENG-039). A release or dispose abandons pending loads and creations; a player created
  for an abandoned request is disposed off the UI thread and never adopted. Unlike engine code its
  awaits resume on the caller's context on purpose; it uses a `System.Threading.Lock`.
- `KaraokeSurface` and `BackgroundSurface` in the WPF (reworked; same API plus
  `NativeLibraryPaths` and `LoadAsync(MediaInputSource)`), Avalonia and WinForms adapters, each
  over a small internal host per adapter (Avalonia and WinForms `LightweightSurfaceHost`). The
  WPF `PresentationMode` maps to each adapter's own path choice (Avalonia: its own choice,
  shared GPU image else frame sink; WinForms `PreferNativeWindow`). Loaded/Unloaded maps to visual-tree attachment (Avalonia) and handle
  creation/destruction (WinForms).
- WinForms `MediaSurface`: when the renderer refuses the window handle (software renderer) or
  `PreferNativeWindow` is off, it attaches a managed frame sink (`WinFormsFrameSink`: the
  Avalonia sink's double buffer and latest-wins publish, a GDI+ `Format32bppPArgb` bitmap written
  only on the UI thread, drawn double-buffered in `OnPaint`). `OverlayContent` /
  `OverlayHitTestVisible` show a host control in an owned, colour-keyed layered window
  (`MediaOverlayForm`: tool window, no activation, click-through unless hit-test visible) that
  follows the surface and its ancestors, on either path.
- Image conversions: `WpfMediaInputSources.FromImageSource`, `AvaloniaMediaInputSources.FromBitmap`
  and `WinFormsMediaInputSources.FromBitmap`, all straight-alpha BGRA copies.
- Every test player opens a smoke window of the two controls with `--lightweight-surfaces`; the
  WinForms player's `--renderer=software` uses the software renderer through the frame sink.
- `scripts/check-presentation-parity.ps1` requires the controls, the Core controller, the
  conversions and the WinForms frame sink and overlay on all adapters.

Slice 3 (`updates/046A_3`):

- The test players share their view helpers in `FatzMedia.Video.Sample.Player.Shared`
  (`Presentation/`): the full-screen chrome controller (2.5 s auto-hide of bars and cursor), the
  process sampler, frame counter and stats line, and the second-screen screen rule over screen
  rectangles; plus the neutral renderer request (`PlayerRendererRequest`) with the GPU-first
  `auto` order (Windows: Direct3D11 GPU, WARP, software; elsewhere Vulkan, software) and the
  `--players`, `--surface`, `--decoding`, `--second-screen` flags. Hosts keep factory
  construction and window/control code; the WPF and WinForms players share
  `Configuration/PlayerRendererSelection.cs` (linked).
- All three players show 1-4 independent players (`--players=`), one view model each. Since
  ENG-039 R1 one `PlayerSetController<TSlot>` (Player.Shared) rebuilds them on toolbar changes,
  runs full screen, F11/Escape and the stats tick, and disposes them before the window closes;
  the windows keep only creation, layout and window state.
- The Avalonia and WinForms adapters have a thin `Player : PlayerCore` facade like the WPF
  one (`CreateAsync` with a platform factory, `Bitmap` load overloads); only the WPF facade has a
  default platform (Windows).
- `scripts/check-presentation-parity.ps1` pins the facades and the shared helpers in every player.

## Base-Visual Transform Pipeline (Stage 030A)

Implemented 2026-08-09; contract revised 2026-08-10 (independent per-channel
RGB gains replace the former tint and color-wash members; `Lightness` removed)
and 2026-08-11 (fixed order changed to hue → saturation → TV-style contrast
gain → brightness offset → per-channel RGB gains; `IncludeOverlays`
whole-composition mode added; Player host reworked to persistent chrome plus
one-at-a-time Sync/Video/Audio/A-V flyouts; MIDI lyrics checkbox removed with
`ShowMidiLyrics = true` always). Stage 030A fixes landed 2026-08-11 (second
pass): the DirectComposition split-path cached base state now carries
`BaseVisualTransform` (root-cause fix for static images — see below), and Loop
moved from the A/V flyout to the persistent transport strip as a stateful icon
button. Closed 2026-08-17 after automated validation (Release 0
warnings/errors, 438 tests, gates, packs, focused final review PASS) and
user-confirmed manual static-image Include Overlays off/on, loop icon, flyout,
and both-renderer smoke. The completed specification lives at
`roadmap/complete/030A_COMPLETED_VisualTransforms.md`; the fixed operation order and
pinned coefficients below are the exact reference implemented by every path.

`IPlayerSession` (and `PlayerCore`) exposes
`BaseVisualTransform { get; set; }` plus a change-only `BaseVisualTransformChanged`
event carrying previous/current `MediaValueChangedEventArgs<BaseVisualTransform>`
(raised through `HostEventDispatcher`). `BaseVisualTransform` is a public
immutable readonly record struct in Core (`Api/BaseVisualTransform.cs`):
`RedGain` / `GreenGain` / `BlueGain` (each [0,2], default `1`),
`HueDegrees` / `Brightness` (default `0`), `Contrast` / `Saturation`
(default `1`), and `IncludeOverlays` (default `false`). There is **no
`Lightness` member**, no tint member, and no color-wash member or preset type.
Init accessors clamp to the pinned ranges and treat NaN as the identity
default, so `default`/`new()` is always `BaseVisualTransform.Identity`
(`IsIdentity == true`); gains at exactly `1` with neutral
hue/brightness/contrast/saturation are identity, and `IncludeOverlays = true`
with all-neutral color math remains identity (byte-identical output).

**Ownership and flow** — Core owns the model, the exact per-stage math
(`Core.Graphics.Composition.BaseVisualTransformMath`, internal), and the
composition-plan carry. The session property delegates to
`MediaPresentationCoordinator.BaseVisualTransform` (lock-protected,
change-only); a change calls `PresentCurrentComposition("base visual transform
changed")`, which re-renders the current composition **without re-uploading
source pixels**. The transform rides on the Layer 0 `Background` layer
descriptor (`MediaCompositionFrame.BaseVisualTransform` /
`MediaCompositionLayer.BaseVisualTransform`) and reaches both renderers through
the same public composition contract — no renderer internals leak into Core.

**Default scope (Layer 0 only)** — with `IncludeOverlays = false` the transform
applies exclusively to the base visual (main video/image and background
video/image on the composition `Background` layer). Clear, wash, CDG overlay,
subtitle, and karaoke text are never transformed, and no extra composition pass
runs: the software renderer engages the transform only for the background/base
draw and passes `BaseVisualTransform.Identity` on the subtitle draw; the D3D11
subtitle pass keeps the legacy `_backgroundPixelShader`.

**Whole-composition mode (`IncludeOverlays = true` + non-identity)** — the same
math is applied to the completed composition as a whole — wash, CDG overlay,
subtitle overlay, and any other overlays included — through a final postprocess
pass. The transform is **moved** off Layer 0 for that frame: both renderers draw
the base visual with identity and apply the transform exactly once to the final
buffer, never double-applying it. `IncludeOverlays = true` with all-neutral
color math stays byte-identical (identity bypass, no extra pass).

**Software exact reference** — `FatzMedia.Video.Software`'s
`SoftwareBaseVisualTransform` mirrors the Core reference math exactly
(unpremultiply to straight sRGB → YIQ hue rotation → Rec.709 saturation →
TV-style contrast gain (`rgb *= Contrast`, black stays black) → brightness
offset (`rgb += Brightness`) → independent per-channel RGB gain →
re-premultiply → round-to-nearest-away-from-zero BGRA8) and is applied only when
the transform is non-identity, so identity output is byte-identical. In
whole-composition mode the renderer skips the per-layer transform and runs
`ApplyFinalTransform` over the completed premultiplied buffer
(`SoftwareBaseVisualTransform.ApplyPremultipliedToPremultiplied`).
`BaseVisualTransformTests.SoftwareMathMatchesCoreReference` and
`SoftwarePremultipliedMathMatchesCoreReference` cross-check the software paths
against the Core reference, and the renderer fixtures pin byte-exact outputs
(`Render_IdentityTransform_IsByteIdentical`,
`Render_TransformDoesNotReachSubtitle`, per-stage fixtures, combined order,
`Render_IncludeOverlaysTransformsCompletedComposition`,
`Render_IncludeOverlaysDoesNotDoubleApplyBackgroundTransform`,
`Render_IncludeOverlaysWithNeutralMathIsByteIdentical`).

**Per-channel RGB gain math** (final stage, per pixel, after all prior stages) —
`R' = clamp(R * RedGain)`, `G' = clamp(G * GreenGain)`,
`B' = clamp(B * BlueGain)`. Gain `0` removes the channel entirely
(`GreenGain=0` + `BlueGain=0` leaves red-only; `RedGain=0` leaves cyan/aqua;
all three `0` is black), gain `1` is neutral, and gain `2` doubles the channel
and clips at 1.

**Direct3D11** — two dedicated pixel shaders implement the same equations
(constant buffer fields `TransformAdjustments` / `TransformBlend` /
`TransformRgbGains`): `PSBaseVisual` (`_baseVisualPixelShader`), bound only when
the layer transform is non-identity in per-layer mode, and
`PSBaseVisualPremultiplied` (`_baseVisualPostPixelShader`), the whole-composition
overwrite pass. Identity backgrounds and the subtitle layer keep `PSBackground`
(`_backgroundPixelShader`), so the identity path is unchanged. In
whole-composition mode the presenter composites the full frame — background
drawn with identity — into a per-target cached offscreen B8G8R8A8 render target
(`_postProcessTargets`, keyed by target ID, recreated on resize, disposed on
reset), then runs `PSBaseVisualPremultiplied` as a no-blend overwrite onto the
final target; the DirectComposition overlay split is disabled in this mode
(`D3D11RendererPresentationServices.CanUseDirectCompositionOverlaySplit`). A
transform change marks `MediaCompositionLayerDirtyFlags.TransformChanged |
RenderRequired` (never `UploadRequired`) in `D3D11CompositionLayerState` —
render-without-upload (covered by `D3D11CompositionLayerStateTests`).

**Split-path base state carries the transform (root-cause fix, 2026-08-11)** —
the DirectComposition overlay split path (`IncludeOverlays = false`) re-presents
its static base only when the cached `DirectCompositionOverlaySplitBaseState`
changes. That state originally omitted `BaseVisualTransform`, so transform
changes were skipped for static images/backgrounds (which present a single
frame), while video — whose frame revisions changed every frame — masked the
bug. The record struct and `CreateDirectCompositionOverlaySplitBaseState` now
include `frame.BaseVisualTransform`, so any transform change invalidates the
cached base state and forces a re-present; pinned by
`D3D11RendererPresentationServicesTests.DirectCompositionBaseStateChangesWhenStaticImageTransformChanges`
(two base states built from the same frame/target differ when only the
transform changes).

**Hardware primary routing** — in `MediaPresentationCoordinator.PresentPrimaryVideoFrame`,
a hardware frame with a non-identity transform routes through
`RenderHardwareVideoCompositionFrame` (composition/shader path) instead of the
direct zero-copy `PresentNativeFrame`; identity keeps the direct native path.
The route is chosen from the transform state at frame-present time.

**Player host UI** — the host keeps a persistent bottom chrome (timeline/seek,
transport Open/Play/Pause/Stop, volume, fullscreen, status strip) and exposes
four **one-at-a-time** flyouts via toggle buttons (Sync, Video, Audio, A/V;
`ActiveFlyout`, active button highlighted). Flyout content is extracted to
`Controls/PlayerFlyoutPanel.xaml`. The **Video flyout** drives the pipeline
live: HUE (−180°…180°), SATURATION (0–2), BRIGHTNESS (−0.25–0.25), CONTRAST
(0.5–1.5), and RED GAIN / GREEN GAIN / BLUE GAIN (0–2) sliders (no Lightness, no
color wash, no preset type) plus an **Include Overlays** checkbox
(`BaseVisualTransform.IncludeOverlays`) assemble a `BaseVisualTransform`
straight into the session property (change-only, render-without-upload), and a
Reset Visual command restores identity (gains `1/1/1`, hue/brightness `0`,
contrast/saturation `1`, Include Overlays unchecked). The **Audio flyout** has
pitch/tempo/normalize and runtime Reset Pitch on Load / Reset Tempo on Load
checkboxes backed by additive `IPlayerSession.ResetPitchOnMediaLoad` /
`ResetTempoOnMediaLoad` properties (`PlayerCore.LoadBehavior.cs` partial
→ mutable `MediaFile` options applied per load), so the Stage 029B config flags
are now also live session toggles. The **A/V flyout** carries Auto Play, Auto
Hide (Stage 029C runtime toggle), the secondary/projector window toggle, video
display mode, presentation mode, and CDG background opacity. **Loop Playback**
lives on the persistent transport strip as a stateful icon button
(`ToggleChromeButtonStyle`, accent highlight when `LoopPlayback` is on,
`ToggleLoopCommand`); the duplicate A/V flyout Loop checkbox was removed
(2026-08-11). The **Sync flyout** keeps the per-item A/V/CDG/subtitle 100ms
offset buttons and reset. Every control works without startup flags; the flags
(`--visual-transform-demo`, `--reset-pitch-on-load`, `--reset-tempo-on-load`,
`--no-auto-hide`) initialize their corresponding controls for compatibility.
`--visual-transform-demo` seeds the demo values (`RedGain=0.85`,
`GreenGain=0.95`, `BlueGain=1.2`, `HueDegrees=30`, `Brightness=0.05`,
`Contrast=1.15`, `Saturation=1.2`; no lightness, Include Overlays off) into the
controls, which then flow through the same live path. The host sliders expose
practical ranges — brightness −0.25…0.25, contrast 0.5…1.5 — while the public
model retains −1…1 and 0…2. **MIDI lyrics** — the host always sets
`ShowMidiLyrics = true`; the former MIDI lyrics checkbox was removed. The status
line reports `Visual transform=IDENTITY|ACTIVE`, `AutoHide=`, and
`Load resets: Pitch=…, Tempo=…` alongside renderer/presentation. Validation
tooling only, not production UI.

## Silence Trimming Analysis Cache (Stage 030B, completed)

Stage 030B is completed (2026-10-16): the contract/cache-foundation, analyzer-scan, and
plain-audio transport-application slices are implemented and owner-confirmed. The public API adds
immutable `SilenceTrimOptions`
(disabled by default: `Enabled = false`; pinned defaults threshold `-50 dBFS`,
minimum qualifying edge silence `0.5 s`, retained edge padding `0.1 s`, independent
`TrimLeading` / `TrimTrailing`), `SilenceRegion` (source-time start/end seconds),
and `MediaAnalysisResult` (source duration, playable start/end with computed
playable duration, effective duration, detected silence regions, normalization
gain). `MediaPlayerConfiguration.SilenceTrim` defaults to the disabled record
value, so current duration, seek, loop, normalization, startup, and end behavior
are unchanged.

Internal `Core/Audio` members implement the pure edge-trim math (`SilenceTrimCalculator`) and
result validation (`MediaAnalysisResultValidator`). The FatzAudio engine finds the silent edges with
FatzAudio's `DetectSilence` at open (local plain non-tracker audio; CDG-paired opens, video, archives
and network sources are excluded) and sets the playable window as the stream's CUE_IN/CUE_OUT, so
play, stop, end and loop follow it natively from the first play. The internal
`IAudioTrimWindowProvider` exposes the active window (`MediaAnalysisResult? ActiveTrimWindow`) to
`AudioPipeline`, which maps source/effective coordinates: effective duration, effective position
(`SourceToEffective`), effective→source seek (`EffectiveToSource`), and progress/end publication in
effective space; a zero playable duration makes `Play` return `false`. The pinned contract lives at
`roadmap/complete/030B_COMPLETED_SilenceTrimmingAnalysisCache.md`.

## Prepared-Next Slot (Stage 031A, implemented — pending manual smoke)

Core owns a depth-one prepared-next slot; hosts own playlists and queues.
`IPlayerSession` exposes `PreparedNext` (immutable `PreparedNextInfo` snapshot),
`AnalyzeAsync`, `PrepareNextAsync`, `ClearPreparedNext`,
`TransitionToPreparedNextAsync`, `AutoTransitionToPreparedNext` (default off), and the
`PreparedNextChanged` / `PreparedNextTransitioned` events. The internal
`Core/Prepared/PreparedNextSlot` state machine (Empty → Analyzing → Ready →
Transitioning → Empty; Ready → Stale when the prepared file's path/length/last-write
identity changes) guards every completion with a generation so cleared or replaced
items never resurrect. Analysis goes through the internal `IMediaFileAnalyzer`; no engine
implements it (FatzAudio measures loudness itself and caches it), so
`AnalyzeAsync` returns no analysis and items reach Ready without one.
Transitions run on the control queue (load, then play); automatic transitions are
queued behind the host `MediaEnded` delivery and Core end completion and are skipped
when the host intervened (transport generation, load generation, slot generation,
loop, or auto flag changed). `Reset` and `Dispose` clear the slot. See
`roadmap/complete/031A_COMPLETED_PreparedNextPlaylistSlot.md`.

## Audio Fades (Stage 031B, implemented — pending manual smoke)

Public `AudioFadePoint`, immutable sorted `AudioFadeEnvelope` (exact-position upsert,
linear interpolation, `AudibleStart` for the leading zero plateau), and
`AudioCrossfadeOptions` (shared duration, disabled by default). Internal
`Core/Audio/Fade/AudioFadeSchedule` turns an envelope into chained linear ramps and
`AudioFadeRunner` applies them (latest wins) to an `IAudioFadeGainTarget`. The FatzAudio
engine implements the target with stream volume ramps, so final gain = envelope x bus volume
(user volume) x FatzAudio's normalization gain.
Fade sessions end on Open/Close/Stop (Stop restores unity). `PlayerCore`
exposes `FadeOutAsync`, `FadeInAsync`, `CancelFade`, and `PreparedNextTransitionFade`,
which turns 031A transitions into fade-through transitions; waits run off the control
queue. Overlapping two-handle crossfades are deferred. See
`roadmap/complete/031B_COMPLETED_AudioFadeCrossfadeModel.md`.

## Network Sources (Stage 014A, implemented — pending manual smoke)

`MediaInputSource.FromUri` creates `NetworkUri` sources (http/https only, optional
`MediaNetworkContent` hint). Behavior branches on `MediaSourceCapabilities` rows from
the public `MediaSourceCapabilityMatrix` (LocalFile, Archive, InMemoryImage,
NetworkFile, NetworkLive), never on URL text. `PipelineMediaEngine` implements internal
`IMediaSourceCapabilityProvider`; `MediaSourceInfo.Capabilities` and
`PlayerCore.CurrentSourceCapabilities` expose the row. Network audio opens through FFmpeg's
network path (`NetworkAudioPolicy`; an engine that implements the internal `INetworkAudioSource`
could take plain http itself, and the FatzAudio engine does not): `PipelineMediaEngine.OpenThroughFfmpeg`
runs the same retried, cancellable open as network video into the soundtrack engine
(`SoundtrackAudioEngine` over `VideoAudioEngine`, attached in Full and Audio mode when the audio
engine offers outputs; FatzAudio plays the decoded sound), with `NetworkTlsPolicy`, the
read-ahead's buffering and the row from `NetworkAudioPolicy.Resolve` (014A's metadata rule), and
raises `BufferingChanged` / `StreamMetadataChanged` through the control queue. ICY titles (FFmpeg's
`icy_metadata_packet`) and Ogg comment updates are read on the reading thread after each packet,
recorded with that packet's time, and raised when the played position reaches them
(`INetworkPlayer.NetworkStreamMetadataChanged` -> `StreamMetadataChanged`). Without an audio
engine network audio is refused. An `.m3u8` with no playable video plays as audio in Full
mode. Only buffered rows gate seeking.
Network sources skip sidecars, silence trim, normalization pre-analysis, and
prepared-next analysis. See `roadmap/complete/014A_COMPLETED_StreamingNetworkPlayback.md`.

### Network Video (Stage 039A, implemented — pending manual smoke)

A network source is video when the hint says so or the URI path has a video extension or
`.m3u8` (`NetworkVideoPolicy.IsVideo`). It opens through FFmpeg's network path:
`MediaDemuxer.Open(url, FfmpegNetworkOptions)` calls `avformat_network_init` once
(`FfmpegNetwork`), installs an interrupt callback (`FfmpegInterrupt`: abort, open cancellation,
deadlines, and the read-stall timer) and passes FFmpeg options derived from the
`NetworkRetryPolicy` (`rw_timeout`, HTTP `reconnect*` only when retries are enabled,
`seg_max_retry`). `VideoPipeline` implements internal `INetworkVideoEngine.OpenNetwork` (one
attempt, no archive/temp file, no embedded-subtitle scan). Since slice 2 the `SharedDemuxer` of a
network source has a read-ahead (`NetworkReadAhead`, queues in the pure `ReadAheadBuffer<T>`): a
reader thread owns every network read and seek and demuxes the registered streams ahead of
playback, up to `MediaPlayerConfiguration.NetworkReadAhead` (`NetworkReadAheadPolicy`: 20 s or
64 MB by default). The video's `VideoAudioEngine` shares that cursor (one connection, one
download; no normalization pre-analysis); local video keeps audio on its own cursor, and the
picture's cursor discards every other stream (ENG-039). A seek to a
buffered forward target is served from the queues (dropped to the keyframe at or before it); any
other seek empties them and the reader seeks, giving up its read in progress through an interrupt
condition. Consumer reads wait for packets except on the playback loops (`NoWait`), Stop (0.5 s)
and the paused render (`NoWait`); a seek's waits give up when a newer seek, Pause or Stop is
queued; the soundtrack pump's waits end with its cancellation. A lone network seek settles on its
exact preview instead of seeking again. `PipelineMediaEngine` runs the
attempts under the policy (`NetworkOpenRetry`, cancellable) and implements internal
`INetworkPlayer`: `PlayerCore.Close`/`Dispose` call `CancelPendingNetworkOpen`
before queueing, and `VideoPipeline.Close` aborts blocked reads first. The capability row comes
from FFmpeg (`NetworkVideoPolicy.Resolve`: progressive by length and byte seeking, HLS by
whether FFmpeg reports a duration); a network video loops only when seekable and not live. A
dropped network does not end a seekable source: when a read fails, or the source ends before its
duration with network failures logged (HLS skips the segments it cannot fetch), the reader seeks
back to the last packets it queued every 0.5-2 s for up to `NetworkReadAheadPolicy.ReconnectFor`
(30 s) and skips what it already queued; only then does the stream end (`Network read failed`).
Each reconnect seek, and every read while a reconnect is in progress, is bounded by what is left
of that window, and a successful seek clears the dropped connection's sticky FFmpeg I/O error (else
the real end reads as a drop). A track shorter than the source ends 2 s after the reader passed its
own end (`AVStream.duration`) instead of counting as starved. Picture-only network video (no
sound, Background mode) holds the playback clock while the picture has no frame and has been
starved for 250 ms, until the resume threshold (`NetworkClockHold`; the pipeline's
`HoldableClock` ends a hold on every transport change). A non-seekable MP4 must yield its first
packet during the open, else it fails with the moov/faststart message and is not retried.
Without the read-ahead, or with `ReconnectFor` zero, a failed read ends the stream at once. `NetworkBufferingMonitor`
(250 ms) turns the read-ahead's state into `BufferingChanged` (a consumer starved for 0.5 s
starts buffering; the resume threshold, 2 s by default, ends it), forwarded through the
coordinator and engine to the player. Modes: Background plays network video (picture only),
Audio plays its soundtrack (`SoundtrackAudioEngine.OpenNetwork`; network soundtracks never loop).
No lock a host's thread can wait on is held across network I/O (ENG-035): `VideoAudioEngine`
opens, reads and seeks its cursor under `_ioGate`, not the `_sync` lock that `Position` and the
setters take; the read-ahead's lock is a leaf held for queue work only; `RenderCurrentFrame` skips (does not wait) while a seek holds the presentation lock;
a seek request supersedes the consumer waits of the read-ahead (and, for a cursor without one,
its in-flight reads and seeks: `FfmpegInterrupt.SupersedeOperationsStartedBefore`); a superseded
read returns `AVERROR_EXIT`, not end of stream; Close makes a seek in progress give up before
aborting the reader.
See `roadmap/complete/039A_COMPLETED_NetworkVideoPlayback.md`.

## Linux Platform Services (Stage 026B, implemented — pending player smoke)

`FatzMedia.Video.Linux` (net10.0, references Core only) supplies
`LinuxPlatformFactory` and the `IPlatformServices`
registrations: host-supplied FFmpeg `.so` loading (dlopen by absolute path, preloaded in
dependency order), a kernel-wait-plus-spin precision waiter, host-configured refresh
timing, software-only hardware-decode services, and an FFmpeg software capability scan. Audio,
its device events and MIDI come from the FatzAudio engine in Core. Renderer choice stays with the
host (software renderer today). Sidecar extension matching in Core is case-insensitive on
case-sensitive file systems. See `roadmap/active/026B_ACTIVE_CrossPlatformPlatformServices.md`.

## Vulkan Renderer Preview (Stage 026A, slice 1)

`FatzMedia.Video.Vulkan` (net10.0, Core and Rendering.Text, Silk.NET.Vulkan) offers
`VulkanPresentationCoordinatorFactory` beside the software and Direct3D11 factories. Slice
1 renders to a primary managed frame-sink surface: GPU clear, nearest-filter background
blit using the software renderer's placement rules, and readback. Transform and
window-swapchain frames are rejected with a diagnostic until later slices. Subtitle and karaoke
rasters (`SkiaSubtitleRasterizer`) are drawn as a premultiplied overlay by `subtitle.frag`, placed
as the software renderer places them, and uploaded only when the subtitle revision changes. A lavapipe
conformance suite compares output with `SoftwareCompositionRenderer`. Since Stage 045A slice 2
FFmpeg decodes on the renderer's device (Vulkan Video) and decoded frames are converted on the
GPU into the background layer (see "Native Video Frames And Hardware Decode").
See `roadmap/active/026A_ACTIVE_CrossPlatformRendererBackends.md`.

## Avalonia Adapter (Stage 027A, slice 1)

`FatzMedia.Video.Avalonia` (net10.0, Core only) provides a composited
`MediaSurface` that attaches one managed frame-sink surface to any
`IPlayerSession`, resizes it with layout bounds x render scaling, and draws the
final frames the host-selected renderer produces; plus `AvaloniaMediaInputSources`.
Since slice 5 its `Role` and `SurfaceId` let a second `MediaSurface` (or the
`SecondaryPresentationWindow` helper, placed full screen on a chosen screen) show the same
session on another screen; every renderer accepts secondary frame-sink and shared-image
surfaces, each rendered at its own size. While the session is in Audio mode (no renderer)
the surface shows only its background. Since Stage 046A its auto-hide, Audio-mode clear and
path enum come from Core and match the WPF and WinForms surfaces (see "Adapter Parity").
It follows the same adapter rules as WPF, enforced by
`scripts/check-adapter-boundary.ps1`. See
`roadmap/active/027A_ACTIVE_UiAdapterImplementations.md`.

Shared GPU image surfaces (Stage 027A slice 2):

- Besides the HWND and frame-sink payloads, Core defines a `shared-gpu-image` surface. Its
  token resolves to an adapter-implemented `IMediaSharedGpuImageConsumer`.
- The renderer negotiates against the consumer's `MediaSharedGpuImageRequest` (handle kinds,
  sync kinds, GPU identity). It then exports a double-buffered `MediaSharedGpuImageSet` of
  plain OS handles: Direct3D11 keyed-mutex shared textures, or Vulkan opaque-fd images with
  optional exported semaphores. On Windows (Stage 045A slice 3) the Vulkan renderer offers
  keyed-mutex Direct3D11 textures that it creates on its device's adapter and imports into Vulkan
  (what Avalonia's default ANGLE compositor takes), and opaque NT-handle images with NT-handle
  semaphores (for Avalonia's Vulkan backend).
- It announces each frame, and the consumer releases it once its compositor has read it.
  The shared `MediaSharedGpuImageRing` keeps the producer side, so a frame is never written
  while the compositor may sample it.
- A renderer that cannot serve the consumer, or rejects the surface, tells it why
  (`OnUnavailable`). The Avalonia `MediaSurface` then attaches its frame sink instead and
  logs the reason.
- Renderers own every GPU object. Adapters see only handles and Avalonia's
  `ICompositionGpuInterop`.
- Each surface, primary or secondary, has its own exported set and ring (slice 5).
- Avalonia presents on the render thread (ENG-066). A composition custom visual (`AvaloniaSharedImageSurface`)
  imports the exported images in the compositor's graphics context and, on each draw, snapshots the newest frame
  and draws it, so a busy UI thread cannot freeze the picture. This goes through Avalonia's `[Unstable]`
  render-interface API, isolated in `RenderThreadGpuImport.cs`; `Avalonia` is pinned to an exact version in the
  csproj, and an upgrade needs that file re-checked and the manual smoke (`VALIDATION.md` 57). There is no app
  option: the frame sink (`AvaloniaFrameSink`: the renderer's thread copies each frame into one of three rotating
  bitmaps, drawn by the same kind of render-thread visual) is only the automatic fallback, or forced for
  diagnostics with `FATZMEDIA_AVALONIA_FRAMESINK=1`.
- Hardware-decoded frames reach the shared set on the GPU (Stage 045A slice 1). The renderer
  re-exports the set when it adopts a decoder's device. If the compositor's GPU differs from the
  decoder's, the LUID check declines it and the surface uses its frame sink.

## Audio Filter Framework (Stage 020A, slice 1)

Filter stages are hosted by the audio engine through `IAudioFilterHost`. The only filter is the
equalizer, driven by public `AudioEqualizerSettings` (`MediaEffects.Equalizer`,
`IPlayerSession.Equalizer`, `EqualizerChanged`); the FatzAudio engine maps it to FatzAudio's built-in
peaking bands (`FatzAudioMappings`), before the fade, user volume and normalization stages. See
`roadmap/complete/020A_COMPLETED_AudioFilterFramework.md`.

## Karaoke audio (balance, MPX, vocal removal)

`IAudioKaraokeHost` (next to `IAudioFilterHost`, and implemented the same way by `FatzAudioEngine`,
`VideoAudioEngine`, `SoundtrackAudioEngine` and the push output) carries public `AudioKaraokeSettings`
(`MediaEffects.Karaoke`, `IPlayerSession.Karaoke`, `KaraokeChanged`). The FatzAudio engines put the balance
on the player's bus (like the volume) and the MPX mode and vocal removal on the open stream
(`FatzAudioMappings.ApplyKaraoke`); the defaults change nothing. The settings are kept across loads and mode
switches and restored by Reset like the equalizer. The test players' Audio flyout has the controls
(`PlayerViewModel.Karaoke.cs`). See `site/articles/audio/karaoke.md`.

## Audio Engine (Stage 037A)

The audio engine is FatzAudio: `FatzMedia.Audio` (the .NET binding in `Audio\` of this repo, by project
reference from Core) behind `IAudioEngine` and Core's internal seams. The code lives in `FatzMedia.Video/Audio/FatzAudio`
(namespace `FatzMedia.Video.Audio`).

- **Selection:** `MediaPlayerConfiguration.AudioEngineFactory` (public `IAudioEngineFactory`). `null`, the
  default, is `FatzAudioEngineFactory`. `PlayerServiceProvider` creates the engine once per player graph
  (not in Background mode); when it throws, a `Bootstrap` warning says so and the player has no audio
  (`SilentAudioEngine`; ENG-033). The engine's `ICdgEngineSource` supplies the CD+G engine, and its
  `IPushAudioOutputSource` the outputs that video audio, soundtracks and network audio through FFmpeg
  play on (`VideoAudioEngine` keeps the FFmpeg side; `FatzAudioPushAudioOutput` is the FatzAudio side).
  An engine without them leaves video silent; without any engine CD+G is not shown (`UnavailableCdgEngine` raises one Warning).
- **Shared mixer:** `FatzAudioMixerHost` owns one FatzAudio engine and a two-deck `DjMixer`; each `FatzAudioMixerDeck` is an
  `IAudioEngineFactory`. A `FatzAudioEngine` made by one holds a `MixerDeckLease` instead of its own engine, output and bus:
  its file streams and push outputs go on that deck. Every fader write goes through one `MixerFader` per deck and one for the
  master, which own the timed moves (native ramps). A player's fade on a deck is one native ramp too (`IAudioNativeFade`,
  `DeckSongFade`); without a deck `AudioFadeRunner` chains ramps by timer. A deck's route (`TrySetRoute`: room, both, headphones
  only) is its native cue switch plus `MixerFader.IsClosed`, which holds the fader down. `SimulatedAudioDevices` is the public
  stand-in for the device list and device losses in tests. Details: `docs/site/articles/audio/mixer-host.md`.
- **Seams:** `IAudioFadeGainTarget` (fades), `IAudioFilterHost` (equalizer), `IAudioAnalysisOpenControl`
  and `IAudioTrimWindowProvider` (trim), `IAudioLoopControl`, `IAudioVolumeSlide`, the normalization
  members of `IAudioEngine`, `IAudioDeviceChangeSource` (device events), `ICdgEngineSource`, `IPushAudioOutputSource`.
- **`FatzAudioEngine`:** one FatzAudio engine, output device and mix bus per player. Position is the
  stream's presentation clock (device latency included). The stream's volume is the fade stage (volume
  ramps); the bus carries the user volume. Loop is FatzAudio's (`Looped` becomes one `PlaybackEnded` per
  wrap while `Playing`; `Ended` a stop). Normalization is FatzAudio's loudness (LUFS) normalization and
  limiter from `MediaPlayerConfiguration.Normalization`; `NormalizationGain` reports FatzAudio's gain for
  the song, `NormalizationGainChanged` fires when its loudness is final, and `IsNormalizationReady` is
  always true (FatzAudio starts on its estimate and glides). Silence trim calls FatzAudio's
  `DetectSilence` at open and sets the window as CUE_IN/CUE_OUT. The audio extensions FatzAudio opens are registered as
  `FileTypes.Audio` when the first engine starts (`FatzAudioFileTypes`); formats it cannot decode go
  through `FfmpegAudioFallback`. It is not an `IMediaFileAnalyzer` (prepared-next analysis is skipped)
  nor an `INetworkAudioSource`: all network audio opens through FFmpeg into the soundtrack engine.
- **Lyrics and CD+G:** `FatzAudioCdgEngine` draws CD+G (classic or scaled with effects,
  `CdgScalingOptions`, changeable while a song plays through `PlayerCore.CdgScaling` and the internal
  `ICdgScalingTarget`); FatzAudio's `LyricSurface` draws MIDI lyrics through `IKaraokeOverlaySource`
  on the subtitle layer. There is no managed CD+G or lyric fallback.
- **Devices:** see "Audio Output Devices".

## CDG Snapshot Ownership (Stage 018A, slice 1)

`CdgRenderSnapshot` is immutable and garbage-collected; it is never pooled. The
presentation coordinator caches the latest one for retained refreshes and video
composition, and renderers only read it during `PresentComposition` (Direct3D11's layer
cache drops the payload). `FatzAudioCdgEngine` builds each snapshot as immutable copies of FatzAudio's picture. See
`roadmap/complete/018A_COMPLETED_CDGSnapshotOwnershipRedesignPooling.md`.

## Session Reset

- `IPlayerSession.Reset(MediaPlayerConfiguration, IEnumerable<string>)` stops all playback, disposes the internal DI container and all engines/coordinators, rebuilds with the new config, and reattaches any existing presentation surfaces.
- Hosts call this instead of creating a new control instance when changing devices or fallback policy.

## Sidecar and Archive Background Policy

- Automatic image/video sidecar backgrounds apply to every non-video, non-image playable main: audio (MP3, FLAC, etc.), MIDI/KAR/MID with or without lyrics, MOD/tracker, CDG, audio+CDG pairs, and future non-visual content.
- The `FileTypes` sets are shared by every player in the process. All engine code changes them, looks extensions up and
  copies them for enumeration through `FileTypes` (one lock), so players can be built at the same moment.
- Sidecar discovery is format-agnostic: it checks `FileTypes.Video` and `FileTypes.Image` extensions beside the main file (same base name).
- `ignoreSidecar: true` or `PlayerCore.AutoBackground = false` disables automatic discovery without disabling an explicitly supplied image/video background.
- Image main files never auto-detect a background. Their background must be explicitly supplied through a load overload.
- Video mains reject backgrounds entirely (both auto and explicit).
- Archive classification precedence: matching audio+CDG pair > audio > standalone CDG > video-only. When audio or CDG exists inside an archive, image/video entries become automatic background candidates rather than taking the main role.
- Supported automatic archive backgrounds include MP3+CDG+image/video, KAR+image/video, audio+image/video, MOD+video, and standalone CDG+image/video.
- Archive-backed backgrounds are stored as archive-path/entry-key references and streamed to a temporary decoder file on demand, avoiding full materialization of large archived videos into managed memory.

`FatzMedia.Video.Wpf.Player` derives from Core `PlayerCore`.

This makes Core commands, properties, and events automatically available through the WPF adapter while keeping adapter-specific additions limited to WPF conversions such as `ImageSource` to `MediaInputSource`.

`MediaSurface` accepts an `IPlayerSession`/player and supplies HWND surfaces to Core. Its `OverlayContent` (WPF, WinForms since Stage 046A slice 2, and Avalonia since the 2026-11-12 audit) is UI chrome only; it is not a media overlay. Media overlay, wash, background, and final composition stay in Core.

## Web media (Stage 060A)

A YouTube link plays through the system web view, behind the same `PlayerCore` controls. Design and limits:
`WEB_PLAYER_DESIGN.md`; user guide: `site/articles/playback/web-media.md`.

- **Core** (`FatzMedia.Video/Web`) holds only the contract: `IWebMediaProvider` and `WebMediaProviders` (address
  detection; today YouTube), `IWebMediaPlayer` (transport, position, volume, events, `SignInAsync`, `SignOutAsync`),
  `WebMediaSupport` (what a web item cannot do) and `MediaInputSourceKind.WebMedia` / `MediaInputSource.Parse`. It
  has no web view reference and no `[DllImport]`.
- **Adapters** own the web view and only pass messages: `FatzMedia.Video.WebView2` (`WebView2MediaPlayer`, the WPF
  `WebMediaView`, the WinForms `WebMediaControl`) and `FatzMedia.Video.WebView2.Avalonia` (`AvaloniaWebMediaPlayer`,
  `WebMediaView` on Avalonia's `NativeWebView`). The player page is served from a virtual https host (WebView2) or a
  loopback server (Avalonia), because YouTube answers error 153 to an embed without a real origin.
- **`PlayerCore.AttachWebMediaPlayer`** (`Api/PlayerCore.WebMedia.cs`): once a web player is attached, `Load` and
  `LoadAsync` send a recognised address to it; every other string is a file path as before. While a web item is
  active the transport, position, duration, state and `Effects.Volume` act on it and the usual events are raised. The
  audio engine is idle; FatzAudio features (pitch, tempo, EQ, fades, normalization, CD+G, prepared-next) do not apply.
- **The no-wait rule:** the web view lives on the host's UI thread, so the synchronous `Load`, `Play`, `Pause` and
  `Seek` only issue the command and return; the answer arrives as events. Controls issued before the item is ready
  are kept and applied when it is.
- **Sign-in** happens in the service's own page in the same persistent web view profile. FatzMedia never sees
  credentials. No extraction, caching or background playback (YouTube developer policies).
