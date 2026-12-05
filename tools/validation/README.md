# Validation harnesses

Manual tools for checks that need real external programs. They are not part of the solution or `dotnet test`.

## crash-guard

Real OBS crash test. A stand-in "game" process starts both guard Workers (`watch-replay`, `watch-recording`) and is then killed.
Passes when OBS's replay buffer and recording both stop, the recording file is kept, and OBS profile/directory/outputs
return to their original state. The short test recording is deleted afterwards.

Requirements: OBS running with obs-websocket enabled (reads port and password from OBS's own config), no OBS output active,
and a published Worker (`.\build.ps1 -Configuration Release -SkipDeploy`).

```powershell
dotnet run --project tools/validation/crash-guard -- `
  dist/Release/CelesteRecHelper/worker/CelesteRecHelper.Worker.exe .rechelper/validation/crash-guard/out
```

Exit code 0 means passed; the summary is printed and written next to the output folder.

## soak

Long-session test of the published Worker without OBS or the game. It simulates many replay saves: each source video
carries its absolute frame number as a row of black/white blocks, is cut with `cut-segments` (and then deleted, as in
the live flow), and all clips are merged with `merge-route`. The merged video is decoded and every frame's number is
read back, so each seam's offset from the ideal start is measured exactly.

Reports cut and merge time, peak Worker memory, peak disk use, repeated frames, and per-seam start error. Passes when
every segment is contiguous and every seam is within 100 ms (the version-1 tolerance, since clock calibration is not
implemented yet).

```powershell
# about a 2-hour session: 150 segments, 5-minute replay buffer
dotnet run --project tools/validation/soak -- `
  dist/Release/CelesteRecHelper/worker/CelesteRecHelper.Worker.exe tools/ffmpeg.exe .rechelper/validation/soak 150 300
```
