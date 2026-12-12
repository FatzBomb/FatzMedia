# Agent rules

The `Audio\` folder of the FatzMedia repo: FatzMedia.Audio. See the root CLAUDE.md.

- Docs are part of every feature: header comments, .NET XML docs (CS1591 is an error in the
  binding) and a `docs/features` page with C and C# examples. The API should be intuitive.
- The .NET package and assembly are `FatzMedia.Audio` (namespace `FatzMedia.Audio`); the native library
  and C API keep their names (`fatzaudio.dll` / `libfatzaudio`, `fa_*`). Never name the managed assembly
  `FatzAudio.dll`: it would collide with the native `fatzaudio.dll` on Windows.
- Build: the VC98 `cl.exe` on PATH must never be picked up; use the Visual Studio 18 2026 generator
  (`docs/building.md`).
- Clean-room: never unpack, decompile or reverse the internals of BASS or any other third-party audio library.
