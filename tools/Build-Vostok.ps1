#requires -Version 7.2
<#
.SYNOPSIS
Build and publish one verified artifact overlay to an isolated run directory.
Never updates repo binaries, LocalMods, or a running game. The overlay contains generated files,
not a complete Workshop package. -ShadersOnly publishes a shader-only development overlay.
#>
[CmdletBinding()]
param(
    [switch]$Shaders,
    [switch]$ShadersOnly,
    [switch]$SkipVerify,
    [string]$ReplayVosr = '',
    [string]$OutputRoot,
    [string]$RunDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. (Join-Path $PSScriptRoot 'Build/ReleaseBundle.ps1')
$modRoot = Split-Path -Parent $PSScriptRoot
$pwsh = (Get-Process -Id $PID).Path
if ($RunDirectory -and $OutputRoot) { throw 'Pass either -RunDirectory or -OutputRoot, not both.' }
if (!$RunDirectory) {
    if (!$OutputRoot) { $OutputRoot = Join-Path ([IO.Path]::GetTempPath()) 'vostok_build' }
    $RunDirectory = Join-Path $OutputRoot ('vostok-' + [guid]::NewGuid().ToString('N'))
}
$RunDirectory = [IO.Path]::GetFullPath($RunDirectory)
Assert-VostokOutsideGame $RunDirectory $env:GamePath
if (Test-Path -LiteralPath $RunDirectory) { throw "Run already exists: $RunDirectory" }
$run = (New-Item -ItemType Directory -Path $RunDirectory).FullName
$stage = Join-Path $run '.bundle.pending'
$destination = Join-Path $run 'bundle'
New-Item -ItemType Directory -Path $stage | Out-Null
$published = $false

function Build-ShaderProfile($Pair, [string]$Output, [string]$SourceRoot) {
    $shaderName = [IO.Path]::GetFileNameWithoutExtension($Pair.Unit.source)
    $source = Join-Path $SourceRoot $Pair.Unit.source
    $defines = @()
    if ($Pair.Unit.Contains('define')) {
        $define = $Pair.Unit.define
        $matchesFound = @(Select-String -LiteralPath (Join-Path $SourceRoot $define.file) -Pattern "const int $($define.constant)\s*=\s*([0-9]+);")
        if ($matchesFound.Count -ne 1 -or $matchesFound[0].Matches.Count -ne 1) { throw "Expected one $($define.constant) constant in $($define.file)" }
        $defines = @("/Defines:$($define.macro)=$($matchesFound[0].Matches[0].Groups[1].Value)")
    }
    & mgfxc $source $Output "/Profile:$($Pair.Profile)" @defines
    if ($LASTEXITCODE -ne 0) { throw "mgfxc failed for $($Pair.Path)" }
    $bytes = [IO.File]::ReadAllBytes($Output)
    if ($bytes.Length -lt 32 -or [Text.Encoding]::ASCII.GetString($bytes, 0, 4) -cne 'MGFX') {
        throw "Invalid MGFX output: $($Pair.Path)"
    }
    if ($bytes[4] -eq 9) {
        # Existing compiler compatibility transform. Native shader load remains a separate gate.
        if ($shaderName -eq 'vehicle_surface') {
            $schema = [Text.Encoding]::Latin1.GetString($bytes)
            $marker = "BeltPoses" + [char]0 + [char]0 + [char]1 + [char]4 + [char]128 + [char]1
            $at = $schema.LastIndexOf($marker, [StringComparison]::Ordinal)
            if ($at -lt 0) { throw "Expected MGFX 9 BeltPoses[128] in $($Pair.Path)" }
            $bytes = [Text.Encoding]::Latin1.GetBytes($schema.Remove($at + $marker.Length - 1, 1))
        }
        $bytes[4] = 8
        [IO.File]::WriteAllBytes($Output, $bytes)
    }
}

Push-Location $modRoot
$previousRollForward = $env:DOTNET_ROLL_FORWARD
try {
    $inventory = Get-VostokShaderInventory $modRoot
    $compileShaders = $Shaders -or $ShadersOnly
    Assert-VostokShaderInputs $modRoot $inventory (!$compileShaders)
    $shaderInputRoot = $modRoot
    $shaderInputPaths = @(Get-VostokShaderInputPaths $inventory)
    if ($compileShaders) {
        $shaderInputRoot = Join-Path $run 'shader-inputs'
        foreach ($path in $shaderInputPaths) {
            $snapshot = Join-Path $shaderInputRoot $path
            [void][IO.Directory]::CreateDirectory((Split-Path -Parent $snapshot))
            Copy-Item -LiteralPath (Join-Path $modRoot $path) -Destination $snapshot
        }
        Assert-VostokShaderInputs $shaderInputRoot $inventory $false
        $env:DOTNET_ROLL_FORWARD = 'Major'
        if (!(Get-Command mgfxc -ErrorAction SilentlyContinue)) { throw 'mgfxc is required to build shaders; no fallback is allowed for -Shaders/-ShadersOnly.' }
    } else {
        Assert-VostokShaderOutputs $modRoot $inventory $true
    }
    $shaderInputReceipt = @($shaderInputPaths | ForEach-Object {
        @{ path = $_; sha256NormalizedText = Get-VostokTextHash (Join-Path $shaderInputRoot $_) }
    })
    $files = [Collections.Generic.List[string]]::new()
    foreach ($pair in Get-VostokShaderProfiles $inventory) {
        $out = Join-Path $stage $pair.Path
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $out))
        if ($compileShaders) { Build-ShaderProfile $pair $out $shaderInputRoot }
        else { Copy-Item -LiteralPath (Join-Path $modRoot $pair.Path) -Destination $out }
        $files.Add($pair.Path)
        Write-Host "[SHADER] $($pair.Path) | SHA256=$((Get-FileHash -LiteralPath $out -Algorithm SHA256).Hash)"
    }
    Assert-VostokShaderOutputs $stage $inventory (!$compileShaders)

    if (!$ShadersOnly) {
        # Verify writes only to the exact newly created caller-owned directory.
        $verifyRun = Join-Path $run 'verify'
        $verify = Join-Path $PSScriptRoot 'Verify-Vostok.ps1'
        & $pwsh -NoProfile -File $verify -Check Both -RunDirectory $verifyRun
        if ($LASTEXITCODE -ne 0) { throw "Client/Server build failed; see $verifyRun." }
        $manifests = @('filelist.xml', 'PluginInfo.xml')
        foreach ($manifest in $manifests) {
            Copy-Item -LiteralPath (Join-Path $modRoot $manifest) -Destination (Join-Path $stage $manifest)
            $files.Add($manifest)
        }
        $gameVersion = [version](([xml](Get-Content -LiteralPath (Join-Path $stage 'filelist.xml') -Raw)).contentpackage.gameversion)
        foreach ($side in 'Client', 'Server') {
            $name = "VostokMod$side"
            $target = Join-Path $stage "Windows/$side"
            [void][IO.Directory]::CreateDirectory($target)
            foreach ($extension in 'dll', 'pdb') {
                $rel = "Windows/$side/$name.$extension"
                Copy-Item -LiteralPath (Join-Path $verifyRun "$side/bin/$name.$extension") -Destination (Join-Path $stage $rel)
                $files.Add($rel)
            }
            Assert-VostokDllPdbPair (Join-Path $target "$name.dll") (Join-Path $target "$name.pdb") $side $gameVersion
        }
        & $pwsh -NoProfile -File $verify -Check Xml -ManifestRoot $stage -ModRoot $modRoot
        if ($LASTEXITCODE -ne 0) { throw 'Release manifest validation failed.' }

        if (!$SkipVerify) {
            $dll = Join-Path $stage 'Windows/Client/VostokModClient.dll'
            $runArgs = @('run', '--project', 'tools/SnowVerify/VostokSnowVerify.csproj', '-c', 'Release',
                '--artifacts-path', (Join-Path $run 'snowverify'), "-p:VostokClientDll=$dll")
            if ($ReplayVosr) { $runArgs += @('--', '--replay', $ReplayVosr) }
            & dotnet @runArgs
            if ($LASTEXITCODE -ne 0) { throw 'VostokSnowVerify failed; bundle not published.' }
        }
    }

    $head = & git rev-parse HEAD 2>$null
    if ($LASTEXITCODE -ne 0) { $head = $null }
    Assert-VostokShaderInputs $shaderInputRoot $inventory (!$compileShaders)
    foreach ($inputFile in $shaderInputReceipt) {
        if ((Get-VostokTextHash (Join-Path $shaderInputRoot $inputFile.path)) -ne $inputFile.sha256NormalizedText) {
            throw "Shader input changed during build: $($inputFile.path); bundle not published."
        }
    }
    $receipt = [ordered]@{
        schema = 1
        run = Split-Path -Leaf $run
        kind = $(if ($ShadersOnly) { 'shaders-only-overlay' } else { 'client-server-overlay' })
        sourceHead = $head
        shaderMode = $(if ($compileShaders) { 'compiled' } else { 'recorded-baseline' })
        recordedShaderBaseline = $(if (!$compileShaders) { $inventory.baseline } else { $null })
        snowVerify = $(if ($ShadersOnly -or $SkipVerify) { 'not-run' } else { 'pass' })
        nativeGame = 'not-run'
        shaderInputs = $shaderInputReceipt
        files = @($files | Sort-Object -CaseSensitive | ForEach-Object {
            @{ path = $_; sha256 = (Get-FileHash -LiteralPath (Join-Path $stage $_) -Algorithm SHA256).Hash }
        })
    }
    $receipt | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $stage 'bundle.json') -Encoding utf8
    Publish-VostokBundle $stage $destination
    $published = $true
    Write-Output "[BUNDLE] $destination"
} finally {
    $env:DOTNET_ROLL_FORWARD = $previousRollForward
    Pop-Location
    if (!$published -and (Test-Path -LiteralPath $stage -PathType Container)) {
        [IO.Directory]::Delete($stage, $true)
    }
}
