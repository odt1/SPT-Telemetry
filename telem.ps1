<#
.SYNOPSIS
    Standalone launcher for the ODT-Telemetry v2 native host CLI (telem.exe).

.DESCRIPTION
    Forwards all arguments directly to the self-contained native telem.exe binary without
    requiring Python or a .NET runtime. Set SPT_PATH or TELEM_SPT_PATH if your SPT install
    is not at C:\Games\SPT (or drop any replay .zip directly onto telem.exe in Explorer).
#>
$ErrorActionPreference = 'Stop'

$exeCandidates = @(
    (Join-Path $PSScriptRoot 'telem.exe'),
    (Join-Path $PSScriptRoot 'Host\bin\Release\net10.0\win-x64\publish\telem.exe'),
    (Join-Path $PSScriptRoot 'Host\bin\Debug\net10.0\telem.exe')
)

$telemExe = $null
foreach ($c in $exeCandidates) {
    if (Test-Path -LiteralPath $c -PathType Leaf) {
        $telemExe = $c
        break
    }
}

if (-not $telemExe) {
    throw "telem.exe not found under $PSScriptRoot. Build/publish Host\Telem.Cli.csproj first."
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
    $input | & $telemExe @args
} else {
    & $telemExe @args
}
exit $LASTEXITCODE
