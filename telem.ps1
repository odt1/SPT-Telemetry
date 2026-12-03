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

$py = Get-Command python -ErrorAction SilentlyContinue
if (-not $py) {
    $py = Get-Command python3 -ErrorAction SilentlyContinue
}
if (-not $py) {
    throw "Python 3.10+ not found on PATH. Install Python (e.g. `winget install Python.Python.3.13`) and retry."
}

& $py.Source $cli @args
exit $LASTEXITCODE
