# Stage 043A.3: the see-through background, checked on screen

Status: implemented; checked in the Avalonia test player on Windows (Direct3D 11 on the GPU, Vulkan, software).

## Why
The owner (2027-01-02): moving backgrounds (drawn backdrops, Lottie) stay their own layer, stacked behind the player, and
the player's picture needs a see-through background. `TransparentBackground` (043A.1) was made for that but had never
been tried with a layer behind it.

## What changed
- **Direct3D 11, bars round video.** Hardware-decoded video without subtitles took the native-frame path, which fills the
  bars with opaque black. With `TransparentBackground` on, Core composes the frame instead (one extra GPU copy); off, the
  path is as before.
- **Direct3D 11, paused pictures.** Switching the option while the layers stayed the same (paused lyrics) was skipped as
  an unchanged refresh. The clear colour now counts as a change. An unchanged refresh is also no longer reported as a
  failed present.
- **Vulkan, pictures with see-through parts.** The background blit replaced the pixels below instead of blending, which was
  wrong over black too. The upload is now blended over the clear colour; opaque pictures and video are copied as before.
- **Avalonia test player.** A **Backdrop** button (and `--backdrop`, `--backdrop=<file>`) shows a moving background behind
  the picture and turns the option on.

- **A framed video** (owner, 2027-01-02). A smaller surface over a picture or a moving backdrop needed nothing new, and
  resizing while the video plays works with Direct3D 11, Vulkan, software and the frame sink. Hosts could not read the video's
  shape, so `PlayerCore.TryGetVideoSize` was added; the test player has a **Frame** button (`--frame`, `--frame=cycle`).
  A resize that changes the surface's shape squeezes the last frame until the next one arrives; keeping the shape avoids it.
  Smoothness on a weak computer is not checked.

## For hosts
Two things are needed in Avalonia: `player.TransparentBackground = true`, and `MediaSurface.Background = null`, because the
surface paints black under its frames by default. Then stack the background below the surface.

## Not covered
- `KaraokeSurface` (an opaque 4:3 canvas by design), native window surfaces (WPF default mode, WinForms), and the
  second-screen window, which has its own black background.
- WPF composited mode: the surface and its host paint black under the frames, so nothing behind shows (read in the
  code, not changed; neither app uses WPF).
- Tested on Windows only; the same renderer code runs on Linux.
