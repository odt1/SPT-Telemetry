<#
.SYNOPSIS
    Builds ODT-Telemetry v3 (Client + Preloader + NativeAOT Host telem.exe) in Release
    and packages dist/SPT-Telemetry-<Version>.zip.

.DESCRIPTION
    Produces a self-contained release archive containing:
      - BepInEx/patchers/ODT-Telemetry.Preloader.dll   (early crash watchdog loader)
      - BepInEx/plugins/ODT-Telemetry/                 (plugin, Shared DLL, OdtHangWatch.dll, presets)
      - SPT-Telemetry-Host/                            (self-contained native telem.exe, WPR profile, docs, skill)

    Pass -SptPath when SPT is not in C:\Games\SPT5 (or set SPT_PATH, or create Spt.User.props).
#>
[CmdletBinding()]
param([string] $SptPath)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$clientProj = Join-Path $root 'Client\Telemetry.Client.csproj'
$preloaderProj = Join-Path $root 'Preloader\Telemetry.Preloader.csproj'
$hostProj = Join-Path $root 'Host\Telem.Cli.csproj'
$extra = @('-p:SptDeploy=false')
if ($SptPath) {
    $SptPath = $SptPath.TrimEnd('\', '/')
    $extra += "-p:SptPath=$SptPath"
}

$releaseBin = Join-Path $root 'Client\bin\Release'
if (Test-Path -LiteralPath $releaseBin) { Remove-Item -LiteralPath $releaseBin -Recurse -Force }

$stage = Join-Path $root 'bin\package'
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }

dotnet build $clientProj -c Release -nologo -v minimal @extra
if ($LASTEXITCODE -ne 0) { throw 'Client Release build failed.' }

dotnet build $preloaderProj -c Release -nologo -v minimal @extra
if ($LASTEXITCODE -ne 0) { throw 'Preloader Release build failed.' }

dotnet publish $hostProj -c Release -r win-x64 -nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw 'Host NativeAOT publish failed. Run inside an MSVC devshell if cl/link are not on PATH.' }

$propsRaw = dotnet msbuild $clientProj -nologo -p:Configuration=Release @extra -getProperty:ModName -getProperty:Version -getProperty:SptPackageSubDir
if ($LASTEXITCODE -ne 0) { throw "MSBuild property query failed (exit code $LASTEXITCODE)." }
$props = ($propsRaw -join "`n") | ConvertFrom-Json
$version = $props.Properties.Version
$pluginStage = Join-Path $stage $props.Properties.SptPackageSubDir

# Stage BepInEx 6 preloader patcher DLL (net10.0)
$patcherStage = Join-Path $stage 'BepInEx\patchers'
New-Item -ItemType Directory -Force -Path $patcherStage | Out-Null
$preloaderDll = Join-Path $root 'Preloader\bin\Release\net10.0\ODT-Telemetry.Preloader.dll'
Copy-Item -LiteralPath $preloaderDll -Destination $patcherStage -Force

# Include README + LICENSE inside the plugin folder as well.
foreach ($doc in @('README.md', 'LICENSE')) {
    $src = Join-Path $root $doc
    if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination $pluginStage -Force }
}

# Stage the self-contained native telem.exe host CLI, WPR profile, docs, LLM skill, and examples under SPT-Telemetry-Host/.
$hostStage = Join-Path $stage 'SPT-Telemetry-Host'
New-Item -ItemType Directory -Force -Path $hostStage | Out-Null

$telemExe = Join-Path $root 'Host\bin\Release\net10.0\win-x64\publish\telem.exe'
Copy-Item -LiteralPath $telemExe -Destination $hostStage -Force

foreach ($file in @('README.md', 'AGENTS.md', 'LICENSE')) {
    $src = Join-Path $root $file
    if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination $hostStage -Force }
}

$toolsStage = Join-Path $hostStage 'tools'
New-Item -ItemType Directory -Force -Path $toolsStage | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'tools\eft_cpu.wprp') -Destination $toolsStage -Force

foreach ($dirName in @('docs', 'skills', 'examples')) {
    $srcDir = Join-Path $root $dirName
    if (Test-Path -LiteralPath $srcDir) {
        $dstDir = Join-Path $hostStage $dirName
        Copy-Item -LiteralPath $srcDir -Destination $dstDir -Recurse -Force
        Get-ChildItem -LiteralPath $dstDir -Recurse -Directory -Filter '__pycache__' -ErrorAction SilentlyContinue |
            Remove-Item -Recurse -Force
        Get-ChildItem -LiteralPath $dstDir -Recurse -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Extension -in '.pyc', '.pyo' } |
            Remove-Item -Force
    }
}

# Assert all required plugin, preloader, native, preset, and host files were staged before zipping.
$requiredFiles = @(
    (Join-Path $patcherStage 'ODT-Telemetry.Preloader.dll'),
    (Join-Path $pluginStage 'ODT-Telemetry.dll'),
    (Join-Path $pluginStage 'ODT-Telemetry.Shared.dll'),
    (Join-Path $pluginStage 'OdtHangWatch.dll'),
    (Join-Path $pluginStage 'presets\unity_shadows_ab.json'),
    (Join-Path $hostStage 'telem.exe'),
    (Join-Path $hostStage 'tools\eft_cpu.wprp')
)
$missing = @($requiredFiles | Where-Object { -not (Test-Path -LiteralPath $_ -PathType Leaf) })
if ($missing.Count -gt 0) {
    throw ("Packaging aborted - missing required staged file(s):`n  " + ($missing -join "`n  "))
}
$presetsStage = Join-Path $pluginStage 'presets'
$stagedPresets = @(Get-ChildItem -LiteralPath $presetsStage -Filter '*.json' -File -ErrorAction SilentlyContinue)
if ($stagedPresets.Count -eq 0) {
    throw "Packaging aborted - no preset JSON files staged under $presetsStage."
}
$forbidden = @(Get-ChildItem -LiteralPath $stage -Recurse -File -ErrorAction SilentlyContinue |
    Where-Object { $_.Extension -in '.pdb', '.pyc', '.pyo' -or $_.Name -ieq 'Newtonsoft.Json.dll' })
if ($forbidden.Count -gt 0) {
    throw ("Packaging aborted - forbidden file(s) staged (debug/cache or interop-shadowing DLL):`n  " + (($forbidden | ForEach-Object { $_.FullName }) -join "`n  "))
}

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$zip = Join-Path $dist ('SPT-Telemetry-{0}.zip' -f $version)
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }

Add-Type -AssemblyName System.IO.Compression
$stageFull = [IO.Path]::GetFullPath($stage).TrimEnd('\', '/')
$stagePrefix = $stageFull + [IO.Path]::DirectorySeparatorChar
$stagedFiles = Get-ChildItem -LiteralPath $stageFull -Recurse -File | Sort-Object FullName
$utf8NoBom = [Text.UTF8Encoding]::new($false)
$fs = [IO.File]::Open($zip, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    $archive = New-Object IO.Compression.ZipArchive($fs, [IO.Compression.ZipArchiveMode]::Create, $false, $utf8NoBom)
    try {
        foreach ($item in $stagedFiles) {
            $full = [IO.Path]::GetFullPath($item.FullName)
            $rel = $full.Substring($stagePrefix.Length).Replace('\', '/')
            $entry = $archive.CreateEntry($rel, [IO.Compression.CompressionLevel]::Optimal)
            $entryStream = $entry.Open()
            try {
                $srcStream = [IO.File]::OpenRead($full)
                try {
                    $srcStream.CopyTo($entryStream)
                } finally {
                    $srcStream.Dispose()
                }
            } finally {
                $entryStream.Dispose()
            }
        }
    } finally {
        $archive.Dispose()
    }
} finally {
    $fs.Dispose()
}

Write-Host "`nPackaged $zip"
Get-ChildItem -LiteralPath $stage -Recurse -File | ForEach-Object { '  ' + $_.FullName.Substring($stage.Length + 1) }
