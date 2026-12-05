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
