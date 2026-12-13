<#
.SYNOPSIS
    Standalone launcher for the ODT-Telemetry v2 native host CLI (telem.exe).

.DESCRIPTION
    Forwards all arguments directly to the self-contained native telem.exe binary without
    requiring Python or a .NET runtime. Set SPT_PATH or TELEM_SPT_PATH if your SPT install
    is not at C:\Games\SPT (or drop any replay .zip directly onto telem.exe in Explorer).
#>
$ErrorActionPreference = 'Stop'

$siblingExe = Join-Path $PSScriptRoot 'telem.exe'
$telemExe = $null
if (Test-Path -LiteralPath $siblingExe -PathType Leaf) {
    $telemExe = $siblingExe
} else {
    $buildCandidates = @(
        (Join-Path $PSScriptRoot 'Host\bin\Release\net10.0\win-x64\publish\telem.exe'),
        (Join-Path $PSScriptRoot 'Host\bin\Debug\net10.0\telem.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
        ForEach-Object { Get-Item -LiteralPath $_ } |
        Sort-Object LastWriteTimeUtc -Descending
    if ($buildCandidates.Count -gt 0) {
        $telemExe = $buildCandidates[0].FullName
    }
}

$wantsStdin = $false
foreach ($arg in $args) {
    $s = [string]$arg
    if ($s -eq '-' -or $s -eq '--file=-') {
        $wantsStdin = $true
        break
    }
}

if ($telemExe) {
    if ($wantsStdin -and $MyInvocation.ExpectingInput) {
        $input | & $telemExe @args
    } else {
        & $telemExe @args
    }
    exit $LASTEXITCODE
}

$proj = Join-Path $PSScriptRoot 'Host\Telem.Cli.csproj'
if (Test-Path -LiteralPath $proj -PathType Leaf) {
    if ($wantsStdin -and $MyInvocation.ExpectingInput) {
        $input | dotnet run --project $proj -- @args
    } else {
        dotnet run --project $proj -- @args
    }
    exit $LASTEXITCODE
}

throw "telem.exe not found under $PSScriptRoot. Build/publish Host\Telem.Cli.csproj first."
