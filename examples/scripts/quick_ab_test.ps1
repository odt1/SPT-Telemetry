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
    [switch] $ComparePrevious
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$telem = Join-Path $repoRoot 'telem.ps1'

Write-Host '=== 1. Verifying environment & live control plane ==='
& $telem doctor
if ($LASTEXITCODE -ne 0) { throw 'telem doctor reported a missing required prerequisite.' }

$statusJson = & $telem status
if ($LASTEXITCODE -ne 0) { throw 'Game control plane is not reachable on 127.0.0.1:7777.' }
$status = $statusJson | ConvertFrom-Json
if (-not $status.in_raid) {
    throw "Player is currently on '$($status.screen)' (not in raid). Load into a raid first."
}
Write-Host ("In raid on '{0}' — FPS p50={1:N1} ms, bots_alive={2}, clouds={3:N2}" -f `
    $status.map, $status.perf.p50_ms, $status.bots.alive, $status.environment.clouds)

if ($SavePose) {
    Write-Host "`n=== 2. Saving pose '$PoseName' ==="
    @{ save = $PoseName } | ConvertTo-Json -Compress | & $telem action raid pose --file -
} else {
    Write-Host "`n=== 2. Loading pose '$PoseName' (skip if not saved yet) ==="
    try {
        @{ load = $PoseName } | ConvertTo-Json -Compress | & $telem action raid pose --file -
    } catch {
        Write-Warning "Pose '$PoseName' not saved yet; pass -SavePose on the first run to save your current spot."
    }
}

Write-Host "`n=== 3. Running elevated A/B benchmark ($Preset) ==="
Write-Host 'Alt-Tab back into the game during the 3-second countdown and keep the window focused!'
& $telem bench $Preset --etw --presentmon --snapshots shadows
if ($LASTEXITCODE -ne 0) { throw "Benchmark failed with exit code $LASTEXITCODE" }

Write-Host "`n=== 4. Top 10 Main-Thread ETW Hotspots (latest capture) ==="
& $telem sql latest "SELECT phase_name, module, symbol, is_jit, samples, pct_role FROM v_etw_hotspots WHERE thread_role = 'Main' ORDER BY samples DESC LIMIT 10"

if ($ComparePrevious) {
    Write-Host "`n=== 5. Comparing previous capture (latest~1) vs latest ==="
    & $telem compare latest~1 latest --phases-a 0,2,4 --phases-b 0,2,4
}
