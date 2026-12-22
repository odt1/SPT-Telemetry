<#
.SYNOPSIS
    Example scripted PowerShell workflow for a repeatable SPT-Telemetry v3.0 (SPT 5.0) A/B benchmark.

.DESCRIPTION
    Demonstrates:
      1. Checking prerequisites and live game connectivity (`doctor --json` + `status`)
      2. Saving or reloading a named raid camera pose via key=value shorthand
      3. Validating and running a bracketed interleaved A/B benchmark preset
      4. Generating a self-contained HTML report and comparing against the previous capture

    Run from PowerShell while standing in an active raid (enable Control Plane + Remote Control in BepInEx F12,
    or run `telem.dev on` in the in-game `~` console for an in-memory dev session).
#>
[CmdletBinding()]
param(
    [string] $Preset = 'unity_shadows_ab.json',
    [string] $PoseName = 'test_spot',
    [switch] $SavePose,
    [switch] $ComparePrevious
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$telem = Join-Path $repoRoot 'telem.exe'
if (-not (Test-Path -LiteralPath $telem -PathType Leaf)) {
    throw "telem.exe not found at '$telem'. Publish Host\Telem.Cli.csproj first (or place telem.exe next to examples/)."
}

Write-Host '=== 1. Verifying environment & live control plane ==='
$docJson = & $telem doctor --json
if ($LASTEXITCODE -ne 0) { throw 'telem doctor failed.' }
$doc = ($docJson -join "`n") | ConvertFrom-Json
if (-not $doc.control_plane -or -not $doc.control_plane.reachable) {
    throw 'Game control plane is not reachable on 127.0.0.1:7777. Enable Control Plane -> Enable HTTP Control Plane in BepInEx F12.'
}
if (-not $doc.control_plane.remote_control_enabled) {
    throw "Remote control is disabled. Enable 'Control Plane -> Enable Remote Control' in BepInEx F12 before running this script."
}

$statusJson = & $telem status
if ($LASTEXITCODE -ne 0) { throw 'telem status failed.' }
$statusEnv = ($statusJson -join "`n") | ConvertFrom-Json
$status = if ($statusEnv.PSObject.Properties['data'] -and $statusEnv.data) { $statusEnv.data } else { $statusEnv }
if (-not $status.in_raid) {
    throw "Player is currently on '$($status.screen)' (not in raid). Load into a raid first."
}
Write-Host ("In raid on '{0}' - p50={1:N1} ms, bots_alive={2}, clouds={3:N2}" -f `
    $status.map, $status.perf.p50_ms, $status.bots.alive, $status.environment.clouds)

if ($SavePose) {
    Write-Host "`n=== 2. Saving pose '$PoseName' ==="
    & $telem action raid/pose "save=$PoseName"
    if ($LASTEXITCODE -ne 0) { throw "Failed to save pose '$PoseName' (exit code $LASTEXITCODE)." }
} else {
    Write-Host "`n=== 2. Loading pose '$PoseName' (skip if not saved yet) ==="
    & $telem action raid/pose "load=$PoseName"
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "Pose '$PoseName' could not be loaded (exit code $LASTEXITCODE); pass -SavePose on the first run to save your current spot."
    }
}

Write-Host "`n=== 3. Validating and running A/B benchmark ($Preset) ==="
& $telem bench --validate $Preset
if ($LASTEXITCODE -ne 0) { throw "Benchmark preset '$Preset' failed validation (exit code $LASTEXITCODE)." }

Write-Host 'Alt-Tab back into the game and keep the window focused while phases run.'
& $telem bench --preset $Preset
if ($LASTEXITCODE -ne 0) { throw "Benchmark failed with exit code $LASTEXITCODE" }

Write-Host "`n=== 4. Generating SUMMARY.md + REPORT.html for latest capture ==="
& $telem report latest --html
if ($LASTEXITCODE -ne 0) { throw "Report generation failed with exit code $LASTEXITCODE" }

if ($ComparePrevious) {
    Write-Host "`n=== 5. Diffing previous capture (latest~1) vs latest ==="
    & $telem diff latest~1 latest
    if ($LASTEXITCODE -ne 0) { throw "Diff failed with exit code $LASTEXITCODE" }
}
