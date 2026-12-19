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

# 1. Optional shader compile + guaranteed MGFX v8 header compliance for Barotrauma 1.15.40.0
if ($Shaders -or $ShadersOnly) {
    $env:DOTNET_ROLL_FORWARD = 'Major'
    $batch = Join-Path $OutputRoot ('mgfx-' + [guid]::NewGuid().ToString('N'))
    $publish = @{}
    $sources = Get-ChildItem -LiteralPath 'Shaders','Content/Vehicles/Shaders' -Filter '*.fx' -File | Sort-Object FullName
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
$cliPdb = Join-Path $latest.FullName 'Client\bin\VostokModClient.pdb'
$srvDll = Join-Path $latest.FullName 'Server\bin\VostokModServer.dll'
$srvPdb = Join-Path $latest.FullName 'Server\bin\VostokModServer.pdb'

function Test-DllPdbPair {
    param([string]$DllPath, [string]$PdbPath, [string]$Label)
    if (-not (Test-Path -LiteralPath $DllPath -PathType Leaf)) { throw "Missing DLL for ${Label}: $DllPath" }
    if (-not (Test-Path -LiteralPath $PdbPath -PathType Leaf)) { throw "Missing PDB for ${Label}: $PdbPath" }
    $dfs = [IO.File]::OpenRead($DllPath)
    $pfs = [IO.File]::OpenRead($PdbPath)
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($dfs)
        $pdbProvider = [System.Reflection.Metadata.MetadataReaderProvider]::FromPortablePdbStream($pfs)
        try {
            $cvEntries = @($pe.ReadDebugDirectory() | Where-Object { $_.Type -eq [System.Reflection.PortableExecutable.DebugDirectoryEntryType]::CodeView })
            if ($cvEntries.Count -eq 0) { throw "No CodeView debug directory in $DllPath" }
            $cv = $pe.ReadCodeViewDebugDirectoryData($cvEntries[0])
            $pdbReader = $pdbProvider.GetMetadataReader()
            $idArr = $pdbReader.DebugMetadataHeader.Id
            $pdbGuidBytes = New-Object byte[] 16
            for ($i = 0; $i -lt 16; $i++) { $pdbGuidBytes[$i] = $idArr[$i] }
            $pdbGuid = [Guid]::new($pdbGuidBytes)
            if ($cv.Guid -ne $pdbGuid) {
                throw "DLL/PDB GUID mismatch for ${Label}: DLL=$($cv.Guid) PDB=$pdbGuid"
            }
            Write-Output "[PAIR-OK] $Label GUID=$($cv.Guid) Age=$($cv.Age)"
        } finally {
            $pdbProvider.Dispose()
            $pe.Dispose()
        }
    } finally {
        $pfs.Dispose()
        $dfs.Dispose()
    }
}

Test-DllPdbPair -DllPath $cliDll -PdbPath $cliPdb -Label 'Client'
Test-DllPdbPair -DllPath $srvDll -PdbPath $srvPdb -Label 'Server'

# 3. Lock-safe paired staging (DLL + PDB together, never kills Barotrauma)
$staged = $false
try {
    Copy-Item -LiteralPath $cliDll -Destination (Join-Path $modRoot 'Windows\Client\VostokModClient.dll') -Force -ErrorAction Stop
    Copy-Item -LiteralPath $cliPdb -Destination (Join-Path $modRoot 'Windows\Client\VostokModClient.pdb') -Force -ErrorAction Stop
    Copy-Item -LiteralPath $srvDll -Destination (Join-Path $modRoot 'Windows\Server\VostokModServer.dll') -Force -ErrorAction Stop
    Copy-Item -LiteralPath $srvPdb -Destination (Join-Path $modRoot 'Windows\Server\VostokModServer.pdb') -Force -ErrorAction Stop
    Test-DllPdbPair -DllPath (Join-Path $modRoot 'Windows\Client\VostokModClient.dll') -PdbPath (Join-Path $modRoot 'Windows\Client\VostokModClient.pdb') -Label 'Staged Client'
    Test-DllPdbPair -DllPath (Join-Path $modRoot 'Windows\Server\VostokModServer.dll') -PdbPath (Join-Path $modRoot 'Windows\Server\VostokModServer.pdb') -Label 'Staged Server'
    $staged = $true
    Write-Output "[STAGE] Updated Windows\{Client,Server}\VostokMod*.{dll,pdb}"
} catch {
    Write-Warning "[STAGE] Live DLLs/PDBs locked or pair check failed: $($_.Exception.Message). Built pair ready at: $($latest.FullName)"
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
