#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$OutDir = '',
    [string]$BuildRoot = '',
    [string]$GameDir = 'D:\_AgentArtifacts\runs\baro_isolated',
    [int]$HoldSeconds = 90,
    [switch]$SkipLive
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = (Resolve-Path "$PSScriptRoot/../../..").Path
} else {
    $RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path
}
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path 'D:\_AgentArtifacts\runs' ('snow-persistence-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
}
$OutDir = [IO.Path]::GetFullPath($OutDir)
$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
$modDir = Join-Path $GameDir 'LocalMods\VostokMod'
$env:GamePath ??= 'C:/Steam/steamapps/common/Barotrauma'
$env:SnowRD = '0'
$env:DOTNET_CLI_UI_LANGUAGE = 'en-US'

$backups = @{}
$rc = 2

Push-Location $RepoRoot
try {
    if (-not $SkipLive) {
        $busy = Get-Process Barotrauma, DedicatedServer -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$GameDir\*" }
        if ($busy) { throw "Stand occupied by PID $($busy.Id -join ',')" }
    }
    [void][IO.Directory]::CreateDirectory($OutDir)
    Write-Host "[GATE] RepoRoot=$RepoRoot"
    Write-Host "[GATE] OutDir=$OutDir"

    # 1. Verify 26/26 MGFX v8 shader binaries in RepoRoot and engine parity
    $hashes = [ordered]@{}
    $shaderDirs = @((Join-Path $RepoRoot 'Shaders'), (Join-Path $RepoRoot 'Content\Vehicles\Shaders'))
    $fxSources = @(Get-ChildItem -LiteralPath $shaderDirs -File -Filter '*.fx' | Sort-Object FullName)
    $mgfxOk = ($fxSources.Count -eq 13)
    $mgfxCount = 0
    foreach ($src in $fxSources) {
        foreach ($prof in 'dx11', 'opengl') {
            $bin = Join-Path $src.DirectoryName "$($src.BaseName)_$prof.mgfxo"
            if (!(Test-Path -LiteralPath $bin -PathType Leaf)) { $mgfxOk = $false; continue }
            $b = [IO.File]::ReadAllBytes($bin)
            if ($b.Length -lt 32 -or [Text.Encoding]::ASCII.GetString($b, 0, 4) -cne 'MGFX' -or
                $b[4] -ne 8 -or $b[5] -ne [int]($prof -eq 'dx11')) {
                $mgfxOk = $false
                continue
            }
            $rel = [IO.Path]::GetRelativePath($RepoRoot, $bin)
            $hashes[$rel] = (Get-FileHash -LiteralPath $bin).Hash
            $mgfxCount++
        }
    }
    if (-not $mgfxOk -or $mgfxCount -ne 26) { throw "MGFX v8 check failed ($mgfxCount/26)" }
    Write-Host "[PASS] MGFX v8 verified: 26/26 (DX11 + OpenGL)"

    $gameBaroDll = Join-Path $GameDir 'Barotrauma.dll'
    $steamBaroDll = Join-Path $env:GamePath 'Barotrauma.dll'
    $gameBaroVer = (Get-Item -LiteralPath $gameBaroDll).VersionInfo.FileVersion
    $steamBaroVer = (Get-Item -LiteralPath $steamBaroDll).VersionInfo.FileVersion
    $hashes['Barotrauma.dll'] = (Get-FileHash -LiteralPath $gameBaroDll).Hash
    $hashes['Barotrauma.version'] = $gameBaroVer
    if ($gameBaroVer -ne $steamBaroVer) {
        throw "Engine Barotrauma.dll version mismatch: stand=$gameBaroVer vs GamePath=$steamBaroVer"
    }

    # 2. Build clean Release Client + Server DLLs from RepoRoot (or resolve BuildRoot)
    $clientDll = ''
    $serverDll = ''
    if ([string]::IsNullOrWhiteSpace($BuildRoot)) {
        $buildOut = Join-Path $OutDir 'build'
        $verifyScript = Join-Path $RepoRoot 'tools\Verify-Vostok.ps1'
        & pwsh -NoProfile -File $verifyScript -Check Both -ModRoot $RepoRoot -OutputDirectory $buildOut | Tee-Object (Join-Path $OutDir 'build.log')
        if ($LASTEXITCODE -ne 0) { throw "Build failed (exit=$LASTEXITCODE)" }
        $vDir = @(Get-ChildItem -LiteralPath $buildOut -Directory -Filter 'vostok-*' | Sort-Object LastWriteTime -Descending)
        if ($vDir.Count -lt 1) { throw 'Missing build output directory' }
        foreach ($side in 'Client', 'Server') {
            $log = Join-Path $vDir[0].FullName "$side.log"
            if (!(Select-String -Quiet -LiteralPath $log -Pattern '^\s*0 Error\(s\)') -or
                !(Select-String -Quiet -LiteralPath $log -Pattern '^\s*0 Warning\(s\)')) {
                throw "Build warnings or errors in $side ($log)"
            }
        }
        $clientDll = Join-Path $vDir[0].FullName 'Client\bin\VostokModClient.dll'
        $serverDll = Join-Path $vDir[0].FullName 'Server\bin\VostokModServer.dll'
    } else {
        $br = (Resolve-Path -LiteralPath $BuildRoot).Path
        $clientDll = @(Join-Path $br 'Client\bin\VostokModClient.dll', Join-Path $br 'Client\VostokModClient.dll') | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
        $serverDll = @(Join-Path $br 'Server\bin\VostokModServer.dll', Join-Path $br 'Server\VostokModServer.dll') | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
        if (!$clientDll -or !$serverDll) { throw "Could not find Client/Server DLLs under BuildRoot=$br" }
    }

    $clientSha = (Get-FileHash -LiteralPath $clientDll).Hash
    $serverSha = (Get-FileHash -LiteralPath $serverDll).Hash
    $clientMvid = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($clientDll)).ManifestModule.ModuleVersionId.ToString('D')
    $hashes['VostokModClient.dll'] = $clientSha
    $hashes['VostokModServer.dll'] = $serverSha
    $hashes['mvid'] = $clientMvid
    $hashes['head'] = (& git -C $RepoRoot rev-parse HEAD).Trim()
    foreach ($g in 'SnowPersistence.ps1', 'snow_persistence_sim.cs.tmpl', 'snow_persistence_capture.py', 'snow_persistence_gate.py') {
        $hashes[$g] = (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $g)).Hash
    }
    $hashes | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutDir 'hashes.json') -Encoding UTF8
    Write-Host "[PASS] Client SHA=$clientSha MVID=$clientMvid | Server SHA=$serverSha"

    # 3. Compile & run real SnowPersistenceSim against exact tested VostokModClient.dll
    $simDir = Join-Path $OutDir 'sim_harness'
    $simBin = Join-Path $OutDir 'sim_bin'
    [void][IO.Directory]::CreateDirectory($simDir)
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'snow_persistence_sim.cs.tmpl') -Destination (Join-Path $simDir 'Program.cs') -Force
    $gameRef = $env:GamePath.Replace('/', '\')
    $csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <PlatformTarget>x64</PlatformTarget>
    <AssemblyName>VostokSnowVerify</AssemblyName>
    <ImplicitUsings>disable</ImplicitUsings>
    <Nullable>disable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="VostokModClient"><HintPath>$clientDll</HintPath></Reference>
    <Reference Include="0Harmony"><HintPath>$gameRef\0Harmony.dll</HintPath></Reference>
    <Reference Include="Lidgren.NetStandard"><HintPath>$gameRef\Lidgren.NetStandard.dll</HintPath></Reference>
    <Reference Include="MonoGame.Framework.Windows.NetStandard"><HintPath>$gameRef\MonoGame.Framework.Windows.NetStandard.dll</HintPath></Reference>
    <Reference Include="BarotraumaCore"><HintPath>$gameRef\BarotraumaCore.dll</HintPath></Reference>
    <Reference Include="XNATypes"><HintPath>$gameRef\XNATypes.dll</HintPath></Reference>
    <Reference Include="System.Collections.Immutable"><HintPath>$gameRef\System.Collections.Immutable.dll</HintPath></Reference>
    <Reference Include="Farseer.NetStandard"><HintPath>$gameRef\Farseer.NetStandard.dll</HintPath></Reference>
    <Reference Include="Barotrauma"><HintPath>$gameRef\Barotrauma.dll</HintPath></Reference>
  </ItemGroup>
  <Target Name="PinTestedClient" AfterTargets="Build">
    <Copy SourceFiles="$clientDll" DestinationFolder="`$(TargetDir)" SkipUnchangedFiles="false" />
  </Target>
</Project>
"@
    Set-Content -LiteralPath (Join-Path $simDir 'SnowPersistenceSim.csproj') -Value $csproj -Encoding UTF8
    & dotnet build (Join-Path $simDir 'SnowPersistenceSim.csproj') -c Release --nologo -v:minimal -o $simBin *> (Join-Path $OutDir 'sim_build.log')
    if ($LASTEXITCODE -ne 0) { throw "SnowPersistenceSim build failed (see $OutDir/sim_build.log)" }

    $simJson = Join-Path $OutDir 'sim_results.json'
    & dotnet (Join-Path $simBin 'VostokSnowVerify.dll') --mod-root $RepoRoot --expected-sha $clientSha --out $simJson | Tee-Object (Join-Path $OutDir 'sim.log')
    $simExit = $LASTEXITCODE
    if ($simExit -eq 2) { throw "SnowPersistenceSim fixture error (exit=2)" }

    # 4. Run existing VostokSnowVerify regression suite against exact tested VostokModClient.dll
    $verBin = Join-Path $OutDir 'verifier'
    $verProj = Join-Path $RepoRoot 'tools\SnowVerify\VostokSnowVerify.csproj'
    & dotnet build $verProj -t:Rebuild -c Release --nologo -v:minimal "-p:VostokClientDll=$clientDll" -o $verBin *> (Join-Path $OutDir 'verifier_build.log')
    if ($LASTEXITCODE -ne 0) { throw "VostokSnowVerify build failed (see $OutDir/verifier_build.log)" }
    $env:VOSTOK_VERIFY_OUTPUT = Join-Path $OutDir 'snowverify_captures'
    $fullOut = & dotnet (Join-Path $verBin 'VostokSnowVerify.dll') 2>&1
    $fullExit = $LASTEXITCODE
    $fullOut | Set-Content -LiteralPath (Join-Path $OutDir 'snowverify_full.log') -Encoding UTF8
    if (!($fullOut -match "runtime client SHA256=$clientSha")) { throw "VostokSnowVerify loaded stale VostokModClient.dll" }
    $fullPassed = @($fullOut -match '^\[PASS\]').Count
    $fullFailed = @($fullOut -match '^\[FAIL\]').Count

    & dotnet (Join-Path $verBin 'VostokSnowVerify.dll') --net16 *> (Join-Path $OutDir 'snowverify_net16.log')
    $net16Exit = $LASTEXITCODE
    & dotnet (Join-Path $verBin 'VostokSnowVerify.dll') --sections-physics *> (Join-Path $OutDir 'snowverify_sections.log')
    $sectionsExit = $LASTEXITCODE
    [ordered]@{
        mgfxCount    = $mgfxCount
        mgfxOk       = $mgfxOk
        fullExit     = $fullExit
        fullPassed   = $fullPassed
        fullFailed   = $fullFailed
        net16Exit    = $net16Exit
        sectionsExit = $sectionsExit
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutDir 'verifier_summary.json') -Encoding UTF8
    Write-Host "[VERIFIER] full: $fullPassed passed / $fullFailed failed (exit=$fullExit) | net16=$net16Exit | sections=$sectionsExit"

    # 5. Deploy tested DLLs to isolated stand (with backup & SHA verification) + run Live SP & MP capture
    if (-not $SkipLive) {
        foreach ($pair in @(@('Client', $clientDll, $clientSha), @('Server', $serverDll, $serverSha))) {
            $side = $pair[0]; $src = $pair[1]; $sha = $pair[2]
            $dst = Join-Path $modDir "Windows\$side\VostokMod$side.dll"
            if ((Get-Item -LiteralPath $dst).LinkType) { throw "Unsafe link target $dst" }
            $bak = Join-Path $OutDir "VostokMod$side.dll.original"
            Copy-Item -LiteralPath $dst -Destination $bak -Force
            $backups[$dst] = $bak
            Copy-Item -LiteralPath $src -Destination $dst -Force
            if ((Get-FileHash -LiteralPath $dst).Hash -ne $sha) { throw "Deploy SHA mismatch for $side" }
        }
        Write-Host "[DEPLOY] Synced Client+Server DLLs to $modDir (SHA verified)"

        & py -3.14 -B -u (Join-Path $PSScriptRoot 'snow_persistence_capture.py') $OutDir --game $GameDir --hold $HoldSeconds | Tee-Object (Join-Path $OutDir 'live_capture.log')
        if ($LASTEXITCODE -ne 0) { throw "Live capture failed (exit=$LASTEXITCODE)" }
    }

    # 6. Run unified analyzer + 1:1 filmstrip & diff heatmap generator
    $gateArgs = @('-3.14', '-B', (Join-Path $PSScriptRoot 'snow_persistence_gate.py'), $OutDir)
    if ($SkipLive) { $gateArgs += '--skip-live' }
    & py @gateArgs | Tee-Object (Join-Path $OutDir 'result.log')
    $rc = $LASTEXITCODE
    if (!(Select-String -Quiet -LiteralPath (Join-Path $OutDir 'result.log') -Pattern '^RESULT [0-9]+ failed, 0 invalid fixtures$')) {
        $rc = 2
    }
} catch {
    $rc = 2
    Write-Host "BLOCKER $_"
} finally {
    foreach ($dst in $backups.Keys) {
        Copy-Item -LiteralPath $backups[$dst] -Destination $dst -Force
        if ((Get-FileHash -LiteralPath $dst).Hash -ne (Get-FileHash -LiteralPath $backups[$dst]).Hash) {
            Write-Warning "Stand DLL restore hash mismatch for $dst"
            $rc = 2
        }
    }
    Pop-Location
}

Write-Host "[GATE] ExitCode=$rc OutDir=$OutDir"
exit $rc
