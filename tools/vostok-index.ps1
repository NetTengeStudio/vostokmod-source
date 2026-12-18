#requires -Version 7.2
<#
.SYNOPSIS
Fast wrapper for tools/VostokIndex (auto-builds once into D:\_AgentArtifacts\runs\vostok_cache\index_bin).
.EXAMPLE
pwsh -File tools/vostok-index.ps1 build --engine
pwsh -File tools/vostok-index.ps1 find SnowField
pwsh -File tools/vostok-index.ps1 outline SnowField.cs
pwsh -File tools/vostok-index.ps1 impact snow.fx
pwsh -File tools/vostok-index.ps1 engine LightManager.RenderLightMap --client
pwsh -File tools/vostok-index.ps1 verify-harmony
#>
[CmdletBinding()]
param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$IndexArgs
)

$ErrorActionPreference = 'Stop'
$modRoot = Split-Path -Parent $PSScriptRoot
$cacheRoot = 'D:\_AgentArtifacts\runs\vostok_cache'
$binDir = Join-Path $cacheRoot 'index_bin'
$dll = Join-Path $binDir 'VostokIndex.dll'
$proj = Join-Path $PSScriptRoot 'VostokIndex\VostokIndex.csproj'
$gamePath = if ($env:GamePath) { $env:GamePath } else { 'C:\Steam\steamapps\common\Barotrauma' }

$needBuild = -not (Test-Path -LiteralPath $dll -PathType Leaf)
if (-not $needBuild) {
    $dllTime = (Get-Item -LiteralPath $dll).LastWriteTimeUtc
    $newestSrc = (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'VostokIndex') -Include '*.cs','*.csproj' -File |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1)
    if ($newestSrc -and $newestSrc.LastWriteTimeUtc -gt $dllTime) { $needBuild = $true }
}

if ($needBuild) {
    Write-Host "[VostokIndex] Building CLI into $binDir ..."
    & dotnet build $proj -c Release --nologo -v:minimal "-p:GamePath=$gamePath" -o $binDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Push-Location $modRoot
try {
    & dotnet $dll @IndexArgs
    exit $LASTEXITCODE
} finally {
    Pop-Location
}
