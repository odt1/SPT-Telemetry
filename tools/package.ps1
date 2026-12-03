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
if ($SptPath) { $extra += "-p:SptPath=$SptPath" }

$stage = Join-Path $root 'bin\package'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }

dotnet build $project -c Release -nologo -v minimal @extra
if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }

$props = dotnet msbuild $project -nologo -p:Configuration=Release @extra -getProperty:ModName -getProperty:Version -getProperty:SptPackageSubDir | ConvertFrom-Json
$version = $props.Properties.Version
$pluginStage = Join-Path $stage $props.Properties.SptPackageSubDir

# Include README + LICENSE inside the plugin folder as well.
foreach ($doc in @('README.md', 'LICENSE')) {
    $src = Join-Path $root $doc
    if (Test-Path $src) { Copy-Item $src -Destination $pluginStage -Force }
}

# Stage the self-contained host CLI, WPR profile, docs, LLM skill, and examples under SPT-Telemetry-Host/.
$hostStage = Join-Path $stage 'SPT-Telemetry-Host'
New-Item -ItemType Directory -Force -Path $hostStage | Out-Null

foreach ($file in @('telem.ps1', 'pyproject.toml', 'README.md', 'AGENTS.md', 'LICENSE')) {
    $src = Join-Path $root $file
    if (Test-Path $src) { Copy-Item $src -Destination $hostStage -Force }
}

$toolsStage = Join-Path $hostStage 'tools'
New-Item -ItemType Directory -Force -Path $toolsStage | Out-Null
Copy-Item (Join-Path $root 'tools\eft_cpu.wprp') -Destination $toolsStage -Force

$telemSrc = Join-Path $root 'tools\telem'
$telemDst = Join-Path $toolsStage 'telem'
New-Item -ItemType Directory -Force -Path $telemDst | Out-Null
Get-ChildItem $telemSrc -Filter '*.py' -File | Copy-Item -Destination $telemDst -Force

foreach ($dirName in @('docs', 'skills', 'examples')) {
    $srcDir = Join-Path $root $dirName
    if (Test-Path $srcDir) {
        Copy-Item $srcDir -Destination (Join-Path $hostStage $dirName) -Recurse -Force
    }
}

# Remove any stray __pycache__ directories from staging.
Get-ChildItem $stage -Directory -Recurse -Filter '__pycache__' -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$zip = Join-Path $dist ('SPT-Telemetry-{0}.zip' -f $version)
if (Test-Path $zip) { Remove-Item $zip }

# ZipFile writes '/' separators as the zip spec requires; Compress-Archive writes '\', which some extractors mangle.
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "`nPackaged $zip"
Get-ChildItem $stage -Recurse -File | ForEach-Object { '  ' + $_.FullName.Substring($stage.Length + 1) }
