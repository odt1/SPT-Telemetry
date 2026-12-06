<#
.SYNOPSIS
    Example scripted PowerShell workflow for a repeatable SPT-Telemetry A/B benchmark.

.DESCRIPTION
    Demonstrates:
      1. Checking prerequisites and live game connectivity (`doctor` + `status`)
      2. Saving or reloading a named raid camera pose via quote-safe stdin piping
      3. Running a bracketed interleaved A/B benchmark with WPR ETW + PresentMon
      4. Running a targeted DuckDB SQL check and comparing against the previous capture

    Run from an Administrator PowerShell while standing in an active raid.
#>
[CmdletBinding()]
param(
    [string] $Preset = 'sun_shadows.json',
    [string] $PoseName = 'test_spot',
    [switch] $SavePose,
    [switch] $ComparePrevious,
    [string] $PhasesA = '',
    [string] $PhasesB = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$telem = Join-Path $repoRoot 'telem.ps1'

Write-Host '=== 1. Verifying environment & live control plane ==='
& $telem doctor
if ($LASTEXITCODE -ne 0) { throw 'telem doctor reported a missing required prerequisite.' }

$statusJson = & $telem status
if ($LASTEXITCODE -ne 0) { throw 'Game control plane is not reachable on 127.0.0.1:7777.' }
$status = ($statusJson -join "`n") | ConvertFrom-Json
if (-not $status.control_plane -or -not $status.control_plane.remote_control_enabled) {
    throw "Remote control is disabled. Enable 'Control Plane -> Enable Remote Control' in BepInEx F12 before running this script."
}
if (-not $status.in_raid) {
    throw "Player is currently on '$($status.screen)' (not in raid). Load into a raid first."
}
Write-Host ("In raid on '{0}' - p50={1:N1} ms, bots_alive={2}, clouds={3:N2}" -f `
    $status.map, $status.perf.p50_ms, $status.bots.alive, $status.environment.clouds)

if ($SavePose) {
    Write-Host "`n=== 2. Saving pose '$PoseName' ==="
    @{ save = $PoseName } | ConvertTo-Json -Compress | & $telem action raid pose --file -
    if ($LASTEXITCODE -ne 0) { throw "Failed to save pose '$PoseName' (exit code $LASTEXITCODE)." }
} else {
    Write-Host "`n=== 2. Loading pose '$PoseName' (skip if not saved yet) ==="
    @{ load = $PoseName } | ConvertTo-Json -Compress | & $telem action raid pose --file -
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "Pose '$PoseName' could not be loaded (exit code $LASTEXITCODE); pass -SavePose on the first run to save your current spot."
    }
}

Write-Host "`n=== 3. Running elevated A/B benchmark ($Preset) ==="
Write-Host 'Alt-Tab back into the game during the 3-second countdown and keep the window focused!'
& $telem bench $Preset --etw --presentmon --snapshots shadows
if ($LASTEXITCODE -ne 0) { throw "Benchmark failed with exit code $LASTEXITCODE" }

Write-Host "`n=== 4. Top 10 Main-Thread ETW Hotspots (latest capture) ==="
& $telem sql latest "SELECT phase_name, module, symbol, is_jit, samples, pct_role FROM v_etw_hotspots WHERE thread_role = 'Main' ORDER BY samples DESC LIMIT 10"
if ($LASTEXITCODE -ne 0) { throw "SQL query failed with exit code $LASTEXITCODE" }

if ($ComparePrevious) {
    Write-Host "`n=== 5. Comparing previous capture (latest~1) vs latest ==="
    $compareArgs = @('compare', 'latest~1', 'latest')
    if ($PhasesA) { $compareArgs += @('--phases-a', $PhasesA) }
    if ($PhasesB) { $compareArgs += @('--phases-b', $PhasesB) }
    & $telem @compareArgs
    if ($LASTEXITCODE -ne 0) { throw "Compare failed with exit code $LASTEXITCODE" }
}
