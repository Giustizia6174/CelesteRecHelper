[CmdletBinding()]
param(
    [string]$CelesteDirectory = $env:CELESTE_DIR,
    [switch]$SkipTests
)
# Builds a Release package and zips it as an Everest mod: dist/CelesteRecHelper-<version>.zip.
# Everest loads a zip in Mods/ directly; everest.yaml must sit at the zip root.
$ErrorActionPreference = 'Stop'

$buildArgs = @{ Configuration = 'Release'; SkipDeploy = $true }
if ($CelesteDirectory) { $buildArgs.CelesteDirectory = $CelesteDirectory }
if ($SkipTests) { $buildArgs.SkipTests = $true }
& (Join-Path $PSScriptRoot 'build.ps1') @buildArgs
if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw 'Build failed.' }

$stage = Join-Path $PSScriptRoot 'dist\Release\CelesteRecHelper'
$version = (Select-String -LiteralPath (Join-Path $PSScriptRoot 'everest.yaml') -Pattern '^\s*Version:\s*(\S+)' |
    Select-Object -First 1).Matches[0].Groups[1].Value

# Every file the mod needs at runtime. A missing one fails the package instead of shipping a broken zip.
$required = @(
    'everest.yaml', 'bin\CelesteRecHelper.dll', 'bin\CelesteRecHelper.Core.dll',
    'Dialog\English.txt', 'Dialog\Simplified Chinese.txt',
    'worker\CelesteRecHelper.Worker.exe', 'tools\ffmpeg.exe', 'tools\ffprobe.exe', 'tools\ffprobe-LICENSE.txt'
)
foreach ($relative in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $stage $relative))) { throw "Package is missing $relative" }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD_PARTY.md') -Destination $stage -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $stage -Force

$zip = Join-Path $PSScriptRoot "dist\CelesteRecHelper-$version.zip"
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
# includeBaseDirectory = false: everest.yaml lands at the zip root.
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "Package: $zip ($([math]::Round((Get-Item -LiteralPath $zip).Length / 1MB, 1)) MB)"
