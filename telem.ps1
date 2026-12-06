<#
.SYNOPSIS
    Standalone launcher for the SPT-Telemetry host CLI (tools/telem/cli.py).

.DESCRIPTION
    Forwards all arguments directly to Python without re-quoting so JSON, SQL queries,
    and comma-separated options survive Windows PowerShell 5.1 and PowerShell 7 cleanly.
    Set SPT_PATH or TELEM_SPT_PATH if your SPT install is not at C:\Games\SPT (or extract
    SPT-Telemetry-Host directly inside your SPT folder for automatic detection).
#>
$ErrorActionPreference = 'Stop'
$cli = Join-Path $PSScriptRoot 'tools\telem\cli.py'
if (-not (Test-Path -LiteralPath $cli)) {
    throw "SPT-Telemetry host CLI not found at $cli"
}

$pyCmd = $null
$pyArgs = @()
foreach ($candidate in @('python', 'python3')) {
    $cmd = Get-Command -Name $candidate -CommandType Application -All -ErrorAction SilentlyContinue |
        Where-Object { $_.Source -and ($_.Source -notlike '*\WindowsApps\python*.exe') } |
        Select-Object -First 1
    if ($cmd) {
        $pyCmd = $cmd.Source
        break
    }
}
if (-not $pyCmd) {
    $pyLauncher = Get-Command -Name 'py' -CommandType Application -All -ErrorAction SilentlyContinue |
        Where-Object { $_.Source -and ($_.Source -notlike '*\WindowsApps\py*.exe') } |
        Select-Object -First 1
    if ($pyLauncher) {
        $pyCmd = $pyLauncher.Source
        $pyArgs = @('-3')
    }
}
if (-not $pyCmd) {
    throw "Python 3.10+ not found on PATH. Install Python (e.g. 'winget install Python.Python.3.13') and retry."
}

$wantsStdin = $false
foreach ($arg in $args) {
    $s = [string]$arg
    if ($s -eq '-' -or $s -eq '--file=-') {
        $wantsStdin = $true
        break
    }
}

if ($wantsStdin -and $MyInvocation.ExpectingInput) {
    $input | & $pyCmd @pyArgs $cli @args
} else {
    & $pyCmd @pyArgs $cli @args
}
exit $LASTEXITCODE
