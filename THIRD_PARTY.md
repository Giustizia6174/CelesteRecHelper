# Third-party software

The release package bundles the following separate programs. They are not part of this project's source.

## FFmpeg (ffmpeg.exe, ffprobe.exe)

- Version: 9.0.2, GyanD "essentials" Windows build, licensed under the GNU GPL v3 (full text: `tools/ffprobe-LICENSE.txt`).
- Project: https://ffmpeg.org/
- Exact build and its source: https://github.com/GyanD/codexffmpeg/releases/tag/9.0.2
- The executables are bundled unmodified and run as separate processes.

## .NET runtime (inside worker/CelesteRecHelper.Worker.exe)

- The Worker is published self-contained, so it carries the .NET 8 runtime (MIT license).
- Project: https://github.com/dotnet/runtime

Celeste and Everest game assemblies are referenced at build time only and are not included.
