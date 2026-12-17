<#
.SYNOPSIS
Unified atomic build, MGFX v8 shader compile, lock-safe DLL staging, XML check, and automated verification for VostokMod.
Never launches or closes Barotrauma / DedicatedServer / LiveLab.
#>
param(
    [switch]$Shaders,
    [switch]$ShadersOnly,
    [switch]$SkipVerify,
    [string]$ReplayVosr = '',
    [string]$OutputRoot = ''
)

$ErrorActionPreference = 'Stop'
$modRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $env:TEMP 'vostok_build'
}
Set-Location $modRoot

# 1. Optional shader compile + guaranteed MGFX v8 header compliance for Barotrauma 1.15.33.2
if ($Shaders -or $ShadersOnly) {
    $env:DOTNET_ROLL_FORWARD = 'Major'
    $batch = Join-Path $OutputRoot ('mgfx-' + [guid]::NewGuid().ToString('N'))
    $publish = @{}
    $sources = Get-ChildItem -LiteralPath 'Shaders','Shaders/LightingV2','Content/Vehicles/Shaders' -Filter '*.fx' -File | Sort-Object FullName
    foreach ($source in $sources) {
        $shaderDir = [IO.Path]::GetRelativePath($modRoot, $source.DirectoryName)
        $shaderName = $source.BaseName
        $defines = @()
        if ($shaderName -in 'motionblur','typeglyph') {
            if ($shaderName -eq 'motionblur') {
                $file = 'Source/Shared/Motion/MotionExposure.cs'
                $constant = 'MaxSamples'
                $macro = 'MOTION_SAMPLES'
            } else {
                $file = 'Source/Client/Hud/TypeGlyphMotion.cs'
                $constant = 'Samples'
                $macro = 'TYPE_SAMPLES'
            }
            $match = Select-String -LiteralPath $file -Pattern "const int $constant\s*=\s*([0-9]+);"
            if ($match.Count -ne 1) { throw "Expected one $constant constant in $file" }
            $defines = @("/Defines:$macro=$($match.Matches[0].Groups[1].Value)")
        }
        New-Item -ItemType Directory -Force (Join-Path $batch $shaderDir) | Out-Null
        foreach ($pair in @(
            @{ Profile = 'DirectX_11'; Out = "$shaderDir\${shaderName}_dx11.mgfxo"; ByteProf = 1 },
            @{ Profile = 'OpenGL';     Out = "$shaderDir\${shaderName}_opengl.mgfxo"; ByteProf = 0 }
        )) {
            $compiled = Join-Path $batch $pair.Out
            mgfxc $source.FullName $compiled "/Profile:$($pair.Profile)" @defines
            if ($LASTEXITCODE -ne 0) { throw "mgfxc failed for ${shaderName} $($pair.Profile)" }
            $bytes = [IO.File]::ReadAllBytes($compiled)
            if ($bytes.Length -lt 32 -or $bytes[0] -ne 77 -or $bytes[1] -ne 71 -or $bytes[2] -ne 70 -or $bytes[3] -ne 88) {
                throw "Invalid MGFX output: $($pair.Out)"
            }
            if ($bytes[4] -eq 9) {
                # MGFX 9 writes 7-bit counts. The one parameter with >=128
                # elements is BeltPoses[128]. MGFX 8 expects a single byte.
                if ($shaderName -eq 'vehicle_surface') {
                    $schema = [Text.Encoding]::Latin1.GetString($bytes)
                    $marker = "BeltPoses" + [char]0 + [char]0 + [char]1 + [char]4 + [char]128 + [char]1
                    $at = $schema.LastIndexOf($marker, [StringComparison]::Ordinal)
                    if ($at -lt 0) { throw "Expected MGFX 9 BeltPoses[128] in $($pair.Out)" }
                    $bytes = [Text.Encoding]::Latin1.GetBytes($schema.Remove($at + $marker.Length - 1, 1))
                }
                $bytes[4] = 8
                [IO.File]::WriteAllBytes($compiled, $bytes)
            }
            if ($bytes[4] -ne 8 -or $bytes[5] -ne $pair.ByteProf) {
                throw "Unexpected MGFX header ($($bytes[4]),$($bytes[5])) in $($pair.Out)"
            }
            $publish[$compiled] = Join-Path $modRoot $pair.Out
            $sha = (Get-FileHash $compiled -Algorithm SHA256).Hash
            Write-Output "[SHADER] $($pair.Out) | $($bytes.Length) B | MGFX v$($bytes[4]) prof=$($bytes[5]) | $sha"
        }
    }
    # Publish only after every profile has passed its format checks.
    foreach ($entry in $publish.GetEnumerator()) {
        Copy-Item -LiteralPath $entry.Key -Destination $entry.Value -Force
    }
    if ($ShadersOnly) { return }
}

# 2. Build Client + Server + XML validation
& '.\tools\Verify-Vostok.ps1' -Check Both -OutputDirectory $OutputRoot
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& '.\tools\Verify-Vostok.ps1' -Check Xml
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$latest = Get-ChildItem $OutputRoot -Directory | Sort-Object LastWriteTime -Descending | Select-Object -First 1
$cliDll = Join-Path $latest.FullName 'Client\bin\VostokModClient.dll'
$srvDll = Join-Path $latest.FullName 'Server\bin\VostokModServer.dll'

# 3. Lock-safe staging (never kills Barotrauma)
$staged = $false
try {
    Copy-Item $cliDll (Join-Path $modRoot 'Windows\Client\VostokModClient.dll') -Force -ErrorAction Stop
    Copy-Item $srvDll (Join-Path $modRoot 'Windows\Server\VostokModServer.dll') -Force -ErrorAction Stop
    $staged = $true
    Write-Output "[STAGE] Updated Windows\Client\VostokModClient.dll and Windows\Server\VostokModServer.dll"
} catch {
    Write-Warning "[STAGE] Live DLLs locked by running Barotrauma process. Built DLLs ready at: $($latest.FullName)"
}

Write-Output ("[HASH] Client=" + (Get-FileHash $cliDll -Algorithm SHA256).Hash)
Write-Output ("[HASH] Server=" + (Get-FileHash $srvDll -Algorithm SHA256).Hash)

# 4. Run VostokSnowVerify against freshly built DLL (and optional .vosr replay)
if (-not $SkipVerify) {
    $runArgs = @('run', '--project', 'tools\SnowVerify\VostokSnowVerify.csproj', '-c', 'Release', "-p:VostokClientDll=$cliDll")
    if (-not [string]::IsNullOrWhiteSpace($ReplayVosr)) {
        $runArgs += @('--', '--replay', $ReplayVosr)
    }
    & dotnet @runArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if (-not $staged) {
    Write-Output "[NOTE] Close Barotrauma and re-run staging to install the newly verified DLLs."
}
