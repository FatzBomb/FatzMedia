# FFmpeg under the LGPL: what an app that ships FatzMedia must do

Updated: 2026-12-12. Engineering notes, not legal advice.

`FatzMedia.Video.Windows` depends on the NuGet package `TqkLibrary.FFmpeg.Lgpl3.Native.Win.x64` 9.0.2
(`LGPL-3.0-or-later`), so the seven FFmpeg DLLs reach an app's `runtimes\win-x64\native` folder with the
package. Checked on the DLLs themselves (2026-12-12): the build line has `--enable-version3` and neither
`--enable-gpl` nor `--enable-nonfree`; all seven report "license: LGPL version 3 or later"; no x264, x265,
xvid, vidstab, rubberband, avisynth or frei0r. (x264 and x265 are encoders; FatzMedia only plays, and
H.264 and H.265 decode with FFmpeg's own LGPL decoders and D3D11 hardware decoding.)

**Never ship a GPL build.** A build with `--enable-gpl` reports "GPL version 3 or later" in its DLLs and would put
the whole app under the GPL. Such builds (the Gyan "full" builds, the `Gpl3` package siblings) are for testing
on a development PC only. To check any set of DLLs: search `avcodec-63.dll` for `--enable-gpl`.

FatzMedia loads the DLLs at run time as separate files (LoadLibrary; FFmpeg.AutoGen is MIT), and FatzAudio does not
use FFmpeg. That is the dynamic linking the LGPL needs. An app that ships these DLLs must:

1. Ship them unmodified, as separate files the user could replace (do not merge them into the exe).
2. Include the LGPL v3 text (`docs/LICENSE.txt` inside the package) in the install folder.
3. Say in the About box or documentation: "This software uses libraries from the FFmpeg project under the LGPL v3."
4. Offer the source: link, on the page where users get the app, to the FFmpeg 9.0.2 source and the build scripts of
   this exact build: tag `ffmpeg-n9.0-2-g03d9533176-win64-lgpl-shared-9.0`, from
   <https://github.com/tqk2811/FFmpegBuild> (built on BtbN's FFmpeg-Builds). FFmpeg source:
   <https://ffmpeg.org/releases/ffmpeg-9.0.2.tar.xz>.
5. Not forbid, in the terms of use, the reverse engineering needed to debug changes to those libraries.
6. List the third-party libraries built into the DLLs (libass, dav1d, opus, libvpx and others, mostly BSD or LGPL)
   with their notices. Take the list from the build's configure line (`--enable-lib...`) and the licenses of
   each.

Codec patents (H.264, HEVC, AAC and others) are a separate question from the copyright licence and depend on the
country where the app is sold.
