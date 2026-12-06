<#
.SYNOPSIS
    Builds SPT-Telemetry in Release and packages dist/SPT-Telemetry-<Version>.zip.

.DESCRIPTION
    Produces a self-contained release archive containing:
      - BepInEx/plugins/ODT-Telemetry/   (drop into your SPT folder)
      - SPT-Telemetry-Host/              (standalone host CLI, WPR profile, docs, LLM skill, and examples)

    Pass -SptPath when SPT is not in C:\Games\SPT (or set SPT_PATH, or create Spt.User.props).
#>
[CmdletBinding()]
param([string] $SptPath)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'Client\Telemetry.Client.csproj'
$extra = @()
if ($SptPath) {
    $SptPath = $SptPath.TrimEnd('\', '/')
    $extra += "-p:SptPath=$SptPath"
}

$releaseBin = Join-Path $root 'Client\bin\Release'
if (Test-Path -LiteralPath $releaseBin) { Remove-Item -LiteralPath $releaseBin -Recurse -Force }

$stage = Join-Path $root 'bin\package'
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }

dotnet build $project -c Release -nologo -v minimal @extra
if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }

$propsRaw = dotnet msbuild $project -nologo -p:Configuration=Release @extra -getProperty:ModName -getProperty:Version -getProperty:SptPackageSubDir
if ($LASTEXITCODE -ne 0) { throw "MSBuild property query failed (exit code $LASTEXITCODE)." }
$props = ($propsRaw -join "`n") | ConvertFrom-Json
$version = $props.Properties.Version
$pluginStage = Join-Path $stage $props.Properties.SptPackageSubDir

# Include README + LICENSE inside the plugin folder as well.
foreach ($doc in @('README.md', 'LICENSE')) {
    $src = Join-Path $root $doc
    if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination $pluginStage -Force }
}

# Stage the self-contained host CLI, WPR profile, docs, LLM skill, and examples under SPT-Telemetry-Host/.
$hostStage = Join-Path $stage 'SPT-Telemetry-Host'
New-Item -ItemType Directory -Force -Path $hostStage | Out-Null

foreach ($file in @('telem.ps1', 'pyproject.toml', 'README.md', 'AGENTS.md', 'LICENSE')) {
    $src = Join-Path $root $file
    if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination $hostStage -Force }
}

$toolsStage = Join-Path $hostStage 'tools'
New-Item -ItemType Directory -Force -Path $toolsStage | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'tools\eft_cpu.wprp') -Destination $toolsStage -Force

$telemSrc = Join-Path $root 'tools\telem'
$telemDst = Join-Path $toolsStage 'telem'
New-Item -ItemType Directory -Force -Path $telemDst | Out-Null
Get-ChildItem -LiteralPath $telemSrc -Filter '*.py' -File | Copy-Item -Destination $telemDst -Force

foreach ($dirName in @('docs', 'skills', 'examples')) {
    $srcDir = Join-Path $root $dirName
    if (Test-Path -LiteralPath $srcDir) {
        Copy-Item -LiteralPath $srcDir -Destination (Join-Path $hostStage $dirName) -Recurse -Force
    }
}

# Remove any stray __pycache__ directories from staging.
Get-ChildItem -LiteralPath $stage -Directory -Recurse -Filter '__pycache__' -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force

# Assert all required plugin, native, preset, and host files were staged before zipping.
$requiredFiles = @(
    (Join-Path $pluginStage 'ODT-Telemetry.dll'),
    (Join-Path $pluginStage 'OdtAllocProf.dll'),
    (Join-Path $pluginStage 'OdtHangWatch.dll'),
    (Join-Path $hostStage 'tools\eft_cpu.wprp'),
    (Join-Path $hostStage 'tools\telem\cli.py'),
    (Join-Path $hostStage 'tools\telem\triage.py')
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

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$zip = Join-Path $dist ('SPT-Telemetry-{0}.zip' -f $version)
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }

# Build ZIP via ZipArchive with explicit '/' entry separators so both PS 5.1 (.NET 4.8) and PS 7 emit spec-compliant paths.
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
