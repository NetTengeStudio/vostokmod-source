#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$OutDir = '',
    [string]$BuildRoot = '',
    [string]$GameDir = 'D:\_AgentArtifacts\runs\baro_isolated',
    [switch]$SkipBuild,
    [switch]$AnalyzeOnly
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
    $OutDir = Join-Path 'D:\_AgentArtifacts\runs' ('shovel-feel-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
}
$OutDir = [IO.Path]::GetFullPath($OutDir)
$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
$modDir = Join-Path $GameDir 'LocalMods\VostokMod'
if ([string]::IsNullOrWhiteSpace($env:GamePath)) {
    $env:GamePath = Join-Path 'C:\Steam\steamapps\common' 'Barotrauma'
}
$env:SnowRD = '0'
$env:DOTNET_CLI_UI_LANGUAGE = 'en-US'

$locks = @()
$backups = [ordered]@{}
$standAcquired = $false
$rc = 2

function Stop-IsolatedStandProcesses([string]$standRoot) {
    $norm = $standRoot.TrimEnd('\') + '\'
    foreach ($name in 'Barotrauma.exe', 'DedicatedServer.exe') {
        $procs = Get-CimInstance Win32_Process -Filter "Name='$name'" -ErrorAction SilentlyContinue |
            Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($norm, [StringComparison]::OrdinalIgnoreCase) }
        foreach ($p in $procs) {
            Stop-Process -Id ([int]$p.ProcessId) -Force -ErrorAction SilentlyContinue
        }
    }
}

function Backup-And-Deploy([string]$src, [string]$dst, [string]$backupRoot, [string]$relKey) {
    if ((Test-Path -LiteralPath $dst) -and (Get-Item -LiteralPath $dst).LinkType) {
        throw "Unsafe link target $dst"
    }
    $bak = Join-Path $backupRoot ($relKey -replace '[:\\\/]', '_')
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $bak))
    if (Test-Path -LiteralPath $dst -PathType Leaf) {
        Copy-Item -LiteralPath $dst -Destination $bak -Force
        $backups[$dst] = $bak
    }
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $dst))
    Copy-Item -LiteralPath $src -Destination $dst -Force
    $srcHash = (Get-FileHash -LiteralPath $src).Hash
    $dstHash = (Get-FileHash -LiteralPath $dst).Hash
    if ($srcHash -ne $dstHash) {
        throw "Deploy SHA mismatch for $relKey"
    }
    return $srcHash
}

Push-Location $RepoRoot
try {
    [void][IO.Directory]::CreateDirectory($OutDir)
    Write-Host "[SHOVEL-FEEL] RepoRoot=$RepoRoot OutDir=$OutDir"

    if (-not $AnalyzeOnly) {
        $busy = Get-Process Barotrauma, DedicatedServer -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -and $_.Path -like "$GameDir\*" }
        if ($busy) { throw "Isolated stand occupied by PID $($busy.Id -join ',')" }
        $standAcquired = $true

        foreach ($d in @($GameDir, "$GameDir\LocalMods", $modDir, "$modDir\Windows", "$modDir\Windows\Client", "$modDir\Windows\Server", "$modDir\Shaders", "$GameDir\Barotrauma.exe")) {
            if ((Test-Path -LiteralPath $d) -and (Get-Item -LiteralPath $d).LinkType) {
                throw "Unexpected junction/symlink $d"
            }
        }
        foreach ($g in @($GameDir, $env:GamePath)) {
            foreach ($f in 'config_player.xml', 'Data/approvedassemblies.xml') {
                $fullLock = Join-Path $g $f
                if (Test-Path -LiteralPath $fullLock -PathType Leaf) {
                    $locks += [IO.File]::Open($fullLock, 'Open', 'Read', 'Read')
                }
            }
        }

        $hashes = [ordered]@{}
        $backupDir = Join-Path $OutDir '_stand_backup'
        [void][IO.Directory]::CreateDirectory($backupDir)

        # 1. Verify & deploy 26/26 MGFX v8 shader binaries from RepoRoot -> baro_isolated (with backup/restore)
        $shaderDirs = @((Join-Path $RepoRoot 'Shaders'), (Join-Path $RepoRoot 'Content\Vehicles\Shaders'))
        $fxSources = @(Get-ChildItem -LiteralPath $shaderDirs -File -Filter '*.fx' | Sort-Object FullName)
        $mgfxCount = 0
        foreach ($src in $fxSources) {
            foreach ($prof in 'dx11', 'opengl') {
                $bin = Join-Path $src.DirectoryName "$($src.BaseName)_$prof.mgfxo"
                if (!(Test-Path -LiteralPath $bin -PathType Leaf)) { throw "Missing MGFX $bin" }
                $b = [IO.File]::ReadAllBytes($bin)
                if ($b.Length -lt 32 -or [Text.Encoding]::ASCII.GetString($b, 0, 4) -cne 'MGFX' -or
                    $b[4] -ne 8 -or $b[5] -ne [int]($prof -eq 'dx11')) {
                    throw "Invalid MGFX v8 header in $bin"
                }
                $rel = [IO.Path]::GetRelativePath($RepoRoot, $bin)
                $standBin = Join-Path $modDir $rel
                $hashes[$rel] = Backup-And-Deploy $bin $standBin $backupDir $rel
                $mgfxCount++
            }
        }
        if ($fxSources.Count -ne 13 -or $mgfxCount -ne 26) { throw "Incomplete MGFX set ($mgfxCount/26)" }
        Write-Host "[PASS] MGFX v8 verified & synced: 26/26 (DX11 + OpenGL)"

        $gameBaroDll = Join-Path $GameDir 'Barotrauma.dll'
        $steamBaroDll = Join-Path $env:GamePath 'Barotrauma.dll'
        $hashes['Barotrauma.dll'] = (Get-FileHash -LiteralPath $gameBaroDll).Hash
        if ($hashes['Barotrauma.dll'] -ne (Get-FileHash -LiteralPath $steamBaroDll).Hash) {
            throw 'Engine Barotrauma.dll mismatch between baro_isolated and GamePath'
        }

        # 2. Build clean Release Client + Server DLLs from RepoRoot (or resolve BuildRoot / SkipBuild)
        $clientDll = ''
        $serverDll = ''
        if (-not $SkipBuild) {
            if ([string]::IsNullOrWhiteSpace($BuildRoot)) {
                $buildOut = Join-Path $OutDir 'build'
                & pwsh -NoProfile -File (Join-Path $RepoRoot 'tools\Verify-Vostok.ps1') -Check Both -ModRoot $RepoRoot -OutputDirectory $buildOut |
                    Tee-Object (Join-Path $OutDir 'build.log')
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
                $clientDll = @(Join-Path $br 'Client\bin\VostokModClient.dll', Join-Path $br 'Client\VostokModClient.dll') |
                    Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
                $serverDll = @(Join-Path $br 'Server\bin\VostokModServer.dll', Join-Path $br 'Server\VostokModServer.dll') |
                    Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
                if (!$clientDll -or !$serverDll) { throw "Could not find Client/Server DLLs under BuildRoot=$br" }
            }
            $hashes['VostokModClient.dll'] = Backup-And-Deploy $clientDll (Join-Path $modDir 'Windows\Client\VostokModClient.dll') $backupDir 'Windows\Client\VostokModClient.dll'
            $hashes['VostokModServer.dll'] = Backup-And-Deploy $serverDll (Join-Path $modDir 'Windows\Server\VostokModServer.dll') $backupDir 'Windows\Server\VostokModServer.dll'
        } else {
            $clientDll = Join-Path $modDir 'Windows\Client\VostokModClient.dll'
            $serverDll = Join-Path $modDir 'Windows\Server\VostokModServer.dll'
            $hashes['VostokModClient.dll'] = (Get-FileHash -LiteralPath $clientDll).Hash
            $hashes['VostokModServer.dll'] = (Get-FileHash -LiteralPath $serverDll).Hash
        }

        $hashes['mvid'] = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($clientDll)).ManifestModule.ModuleVersionId.ToString('D')
        $hashes['head'] = (& git -C $RepoRoot rev-parse HEAD).Trim()
        foreach ($g in 'ShovelFeel.ps1', 'shovel_feel_capture.py', 'shovel_feel_gate.py') {
            $hashes[$g] = (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $g)).Hash
        }
        $hashes | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutDir 'hashes.json') -Encoding UTF8
        Write-Host "[DEPLOY] Client SHA=$($hashes['VostokModClient.dll']) MVID=$($hashes['mvid']) | Server SHA=$($hashes['VostokModServer.dll'])"

        # 3. Run Live SP + Hybrid MP shovel feel capture
        & py -3.14 -B -u (Join-Path $PSScriptRoot 'shovel_feel_capture.py') $OutDir --game $GameDir |
            Tee-Object (Join-Path $OutDir 'live_capture.log')
        if ($LASTEXITCODE -ne 0) { throw "Live capture failed (exit=$LASTEXITCODE)" }
    }

    # 4. Run analyzer & 1:1 10 FPS filmstrip generator
    & py -3.14 -B (Join-Path $PSScriptRoot 'shovel_feel_gate.py') $OutDir |
        Tee-Object (Join-Path $OutDir 'result.log')
    $rc = $LASTEXITCODE
    if (!(Select-String -Quiet -LiteralPath (Join-Path $OutDir 'result.log') -Pattern '^RESULT [0-9]+ failed, 0 invalid fixtures$')) {
        $rc = 2
    }
} catch {
    $rc = 2
    Write-Host "BLOCKER $_"
} finally {
    if ($standAcquired) { Stop-IsolatedStandProcesses $GameDir }
    foreach ($f in $locks) { try { $f.Dispose() } catch {} }
    foreach ($dst in $backups.Keys) {
        Copy-Item -LiteralPath $backups[$dst] -Destination $dst -Force
        if ((Get-FileHash -LiteralPath $dst).Hash -ne (Get-FileHash -LiteralPath $backups[$dst]).Hash) {
            Write-Warning "Stand restore hash mismatch for $dst"
            $rc = 2
        }
    }
    Pop-Location
}

Write-Host "[SHOVEL-FEEL] ExitCode=$rc OutDir=$OutDir"
exit $rc
