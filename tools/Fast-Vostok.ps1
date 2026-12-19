#requires -Version 7.2
<#
.SYNOPSIS
Fast incremental dev build, parallel/cached MGFX v8 shader preview, and static guards for VostokMod.
-Deploy builds an isolated, complete artifact overlay through Build-Vostok.ps1; it never installs to LocalMods.

.EXAMPLE
pwsh -File tools/Fast-Vostok.ps1 -Target Client
pwsh -File tools/Fast-Vostok.ps1 -ShadersOnly -ShaderFilter snow
pwsh -File tools/Fast-Vostok.ps1 -Shaders -Deploy
#>
[CmdletBinding()]
param(
    [switch]$Shaders,
    [switch]$ShadersOnly,
    [switch]$ForceShaders,
    [string]$ShaderFilter = '',
    [ValidateSet('Both', 'DirectX_11', 'OpenGL')]
    [string]$ShaderProfile = 'Both',
    [ValidateSet('Both', 'Client', 'Server', 'None')]
    [string]$Target = 'Both',
    [switch]$Clean,
    [switch]$Deploy,
    [switch]$ReloadShaders,
    [switch]$SkipGuards,
    [switch]$SkipIndex,
    [string]$CacheRoot = 'D:\_AgentArtifacts\runs\vostok_cache',
    [string]$GamePath = $(if ($env:GamePath) { $env:GamePath } else { 'C:\Steam\steamapps\common\Barotrauma' })
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$totalSw = [System.Diagnostics.Stopwatch]::StartNew()
$modRoot = Split-Path -Parent $PSScriptRoot
$msbuildArtifacts = Join-Path $CacheRoot 'msbuild'
$shaderCacheFile = Join-Path $CacheRoot 'shader_cache.json'
$shaderBatchDir = Join-Path $CacheRoot 'mgfx_tmp'
$shaderPreviewRoot = Join-Path $CacheRoot 'shader_preview'

. (Join-Path $PSScriptRoot 'Build/ReleaseBundle.ps1')
Assert-VostokOutsideGame ([IO.Path]::GetFullPath($CacheRoot)) $GamePath
if ($ReloadShaders) { throw 'Fast build does not reload the installed game. The dev shader preview is written to the cache.' }
if ($Deploy) {
    if ((!$ShadersOnly -and $Target -ne 'Both') -or $ShaderFilter -or $ShaderProfile -ne 'Both') {
        throw 'Artifact publication requires both targets and the complete shader reference set; use no -Deploy for a partial dev build.'
    }
    $arguments = @('-OutputRoot', (Join-Path $CacheRoot 'releases'), '-SkipVerify')
    if ($Shaders) { $arguments += '-Shaders' }
    if ($ShadersOnly) { $arguments += '-ShadersOnly' }
    $env:GamePath = $GamePath
    & (Get-Process -Id $PID).Path -NoProfile -File (Join-Path $PSScriptRoot 'Build-Vostok.ps1') @arguments
    if ($LASTEXITCODE -ne 0) { throw "Verified overlay build failed ($LASTEXITCODE)." }
    return
}

New-Item -ItemType Directory -Force -Path $CacheRoot, $msbuildArtifacts, $shaderBatchDir | Out-Null
$env:GamePath = $GamePath

function Get-ShaderInputHash {
    param(
        [string]$FxPath,
        [string[]]$Defines,
        [string]$ProfileName,
        [string]$MgfxcVer
    )
    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.AppendLine("ver=$MgfxcVer|prof=$ProfileName|defs=$($Defines -join ';')")
    $queue = [System.Collections.Generic.Queue[string]]::new()
    $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $full = [IO.Path]::GetFullPath($FxPath)
    $queue.Enqueue($full)
    [void]$seen.Add($full)

    while ($queue.Count -gt 0) {
        $cur = $queue.Dequeue()
        if (-not (Test-Path -LiteralPath $cur -PathType Leaf)) { continue }
        $text = [IO.File]::ReadAllText($cur)
        $h = (Get-FileHash -LiteralPath $cur -Algorithm SHA256).Hash
        [void]$sb.AppendLine("$cur=$h")
        $dir = Split-Path -Parent $cur
        foreach ($m in [regex]::Matches($text, '(?m)^\s*#include\s+"([^"]+)"')) {
            $inc = [IO.Path]::GetFullPath((Join-Path $dir $m.Groups[1].Value))
            if ($seen.Add($inc)) { $queue.Enqueue($inc) }
        }
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes($sb.ToString())
    $sha = [System.Security.Cryptography.SHA256]::HashData($bytes)
    return [Convert]::ToHexString($sha)
}

function Test-MgfxV8Header {
    param([string]$Path, [int]$ExpectedProfByte)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    $b = [IO.File]::ReadAllBytes($Path)
    return ($b.Length -ge 32 -and $b[0] -eq 77 -and $b[1] -eq 71 -and $b[2] -eq 70 -and $b[3] -eq 88 -and $b[4] -eq 8 -and $b[5] -eq $ExpectedProfByte)
}

Push-Location $modRoot
try {
    # =========================================================================
    # 1. INCREMENTAL + PARALLEL MGFX v8 SHADERS
    # =========================================================================
    $compiledShaders = [System.Collections.Generic.List[string]]::new()
    if ($Shaders -or $ShadersOnly) {
        $shSw = [System.Diagnostics.Stopwatch]::StartNew()
        $env:DOTNET_ROLL_FORWARD = 'Major'
        $mgfxcVer = (& dotnet tool list -g | Select-String 'dotnet-mgfxc' | Select-Object -First 1).ToString().Trim()
        if (-not $mgfxcVer) { $mgfxcVer = 'mgfxc-unknown' }

        $cache = @{}
        if (-not $ForceShaders -and (Test-Path -LiteralPath $shaderCacheFile -PathType Leaf)) {
            try {
                $rawCache = Get-Content -LiteralPath $shaderCacheFile -Raw | ConvertFrom-Json -AsHashtable
                if ($rawCache) { $cache = $rawCache }
            } catch { $cache = @{} }
        }

        $sources = @(Get-ChildItem -LiteralPath 'Shaders', 'Content/Vehicles/Shaders' -Filter '*.fx' -File | Sort-Object FullName)
        if (-not [string]::IsNullOrWhiteSpace($ShaderFilter)) {
            $sources = @($sources | Where-Object { $_.BaseName -like "*$ShaderFilter*" -or $_.Name -like "*$ShaderFilter*" })
            if ($sources.Count -eq 0) { throw "No .fx shaders matched -ShaderFilter '$ShaderFilter'." }
        }

        $profiles = switch ($ShaderProfile) {
            'DirectX_11' { @( @{ Profile = 'DirectX_11'; Suffix = 'dx11'; ByteProf = 1 } ) }
            'OpenGL'     { @( @{ Profile = 'OpenGL';     Suffix = 'opengl'; ByteProf = 0 } ) }
            default      { @(
                @{ Profile = 'DirectX_11'; Suffix = 'dx11'; ByteProf = 1 },
                @{ Profile = 'OpenGL';     Suffix = 'opengl'; ByteProf = 0 }
            ) }
        }

        $workItems = [System.Collections.Generic.List[hashtable]]::new()
        $skipped = 0

        foreach ($source in $sources) {
            $shaderDir = [IO.Path]::GetRelativePath($modRoot, $source.DirectoryName)
            $shaderName = $source.BaseName
            $defines = @()
            if ($shaderName -in 'motionblur', 'typeglyph') {
                if ($shaderName -eq 'motionblur') {
                    $file = 'Source/Shared/Motion/MotionExposure.cs'; $constant = 'MaxSamples'; $macro = 'MOTION_SAMPLES'
                } else {
                    $file = 'Source/Client/Hud/TypeGlyphMotion.cs'; $constant = 'Samples'; $macro = 'TYPE_SAMPLES'
                }
                $match = Select-String -LiteralPath $file -Pattern "const int $constant\s*=\s*([0-9]+);"
                if ($match.Count -ne 1) { throw "Expected one $constant constant in $file" }
                $defines = @("/Defines:$macro=$($match.Matches[0].Groups[1].Value)")
            }

            foreach ($pair in $profiles) {
                $relOut = "$shaderDir\${shaderName}_$($pair.Suffix).mgfxo"
                $absOut = Join-Path $shaderPreviewRoot $relOut
                $inHash = Get-ShaderInputHash -FxPath $source.FullName -Defines $defines -ProfileName $pair.Profile -MgfxcVer $mgfxcVer
                $cacheKey = "$relOut"

                if (-not $ForceShaders -and $cache.ContainsKey($cacheKey) -and $cache[$cacheKey] -eq $inHash -and (Test-MgfxV8Header -Path $absOut -ExpectedProfByte $pair.ByteProf)) {
                    $skipped++
                    continue
                }

                $workItems.Add(@{
                    SourceFull = $source.FullName
                    ShaderName = $shaderName
                    RelOut     = $relOut
                    AbsOut     = $absOut
                    TmpOut     = Join-Path $shaderBatchDir ("$([guid]::NewGuid().ToString('N'))_${shaderName}_$($pair.Suffix).mgfxo")
                    Profile    = $pair.Profile
                    ByteProf   = $pair.ByteProf
                    Defines    = $defines
                    InHash     = $inHash
                    CacheKey   = $cacheKey
                })
            }
        }

        if ($workItems.Count -gt 0) {
            $results = $workItems | ForEach-Object -ThrottleLimit 6 -Parallel {
                $item = $_
                $env:DOTNET_ROLL_FORWARD = 'Major'
                $defs = @($item.Defines)
                $out = & mgfxc $item.SourceFull $item.TmpOut "/Profile:$($item.Profile)" @defs 2>&1
                if ($LASTEXITCODE -ne 0) {
                    return [PSCustomObject]@{ Ok = $false; RelOut = $item.RelOut; Error = "mgfxc exit=$LASTEXITCODE : $($out -join ' ')" }
                }
                $bytes = [IO.File]::ReadAllBytes($item.TmpOut)
                if ($bytes.Length -lt 32 -or $bytes[0] -ne 77 -or $bytes[1] -ne 71 -or $bytes[2] -ne 70 -or $bytes[3] -ne 88) {
                    return [PSCustomObject]@{ Ok = $false; RelOut = $item.RelOut; Error = "Invalid MGFX magic in $($item.RelOut)" }
                }
                if ($bytes[4] -eq 9) {
                    if ($item.ShaderName -eq 'vehicle_surface') {
                        $schema = [Text.Encoding]::Latin1.GetString($bytes)
                        $marker = "BeltPoses" + [char]0 + [char]0 + [char]1 + [char]4 + [char]128 + [char]1
                        $at = $schema.LastIndexOf($marker, [StringComparison]::Ordinal)
                        if ($at -lt 0) {
                            return [PSCustomObject]@{ Ok = $false; RelOut = $item.RelOut; Error = "Expected MGFX 9 BeltPoses[128] in $($item.RelOut)" }
                        }
                        $bytes = [Text.Encoding]::Latin1.GetBytes($schema.Remove($at + $marker.Length - 1, 1))
                    }
                    $bytes[4] = 8
                    [IO.File]::WriteAllBytes($item.TmpOut, $bytes)
                }
                if ($bytes[4] -ne 8 -or $bytes[5] -ne $item.ByteProf) {
                    return [PSCustomObject]@{ Ok = $false; RelOut = $item.RelOut; Error = "Unexpected MGFX header ($($bytes[4]),$($bytes[5])) in $($item.RelOut)" }
                }
                return [PSCustomObject]@{
                    Ok       = $true
                    RelOut   = $item.RelOut
                    AbsOut   = $item.AbsOut
                    TmpOut   = $item.TmpOut
                    CacheKey = $item.CacheKey
                    InHash   = $item.InHash
                    Length   = $bytes.Length
                    ByteProf = $item.ByteProf
                }
            }

            $failedSh = @($results | Where-Object { -not $_.Ok })
            if ($failedSh.Count -gt 0) {
                foreach ($f in $failedSh) { Write-Error "[SHADER-FAIL] $($f.RelOut): $($f.Error)" }
                throw "Shader compilation failed ($($failedSh.Count) errors)."
            }

            foreach ($r in $results) {
                [void][IO.Directory]::CreateDirectory((Split-Path -Parent $r.AbsOut))
                Copy-Item -LiteralPath $r.TmpOut -Destination $r.AbsOut -Force
                Remove-Item -LiteralPath $r.TmpOut -Force -ErrorAction SilentlyContinue
                $cache[$r.CacheKey] = $r.InHash
                $compiledShaders.Add($r.RelOut)
                Write-Host "[SHADER] $($r.RelOut) | $($r.Length) B | MGFX v8 prof=$($r.ByteProf)"
            }
            $cache | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $shaderCacheFile -Encoding UTF8
        }

        Write-Host ("[SHADERS] compiled=$($compiledShaders.Count) cached=$skipped elapsed=$([math]::Round($shSw.Elapsed.TotalSeconds, 2))s")

        if ($ShadersOnly) {
            Write-Host ("[DONE] Total elapsed: $([math]::Round($totalSw.Elapsed.TotalSeconds, 2))s")
            return
        }
    }

    # =========================================================================
    # 2. INCREMENTAL PARALLEL MSBUILD (WARM VBCSCompiler + PERSISTENT REFS)
    # =========================================================================
    $cliDll = $null
    $srvDll = $null
    if ($Target -ne 'None') {
        $buildSw = [System.Diagnostics.Stopwatch]::StartNew()
        $assetsMarker = Join-Path $msbuildArtifacts 'obj\VostokModClient\project.assets.json'
        $canNoRestore = (-not $Clean) -and (Test-Path -LiteralPath $assetsMarker -PathType Leaf)

        $projectToBuild = switch ($Target) {
            'Client' { 'tools\Build\Client\VostokModClient.csproj' }
            'Server' { 'tools\Build\Server\VostokModServer.csproj' }
            default  { 'VostokMod.sln' }
        }

        $buildArgs = @(
            'build', $projectToBuild,
            '-c', 'Release',
            '-m',
            '--nologo',
            '-v:minimal',
            "-p:ArtifactsPath=$msbuildArtifacts",
            '-p:UseSharedCompilation=true',
            "-p:GamePath=$GamePath"
        )
        if ($canNoRestore) { $buildArgs += '--no-restore' }
        if ($Clean) { $buildArgs += '--no-incremental' }

        Write-Host "[BUILD] dotnet $($buildArgs -join ' ')"
        & dotnet @buildArgs
        if ($LASTEXITCODE -ne 0) { throw "MSBuild failed with exit code $LASTEXITCODE." }

        if ($Target -in 'Both', 'Client') {
            $cliDll = Join-Path $msbuildArtifacts 'bin\VostokModClient\release\VostokModClient.dll'
            if (-not (Test-Path -LiteralPath $cliDll)) { throw "Built Client DLL not found at $cliDll" }
        }
        if ($Target -in 'Both', 'Server') {
            $srvDll = Join-Path $msbuildArtifacts 'bin\VostokModServer\release\VostokModServer.dll'
            if (-not (Test-Path -LiteralPath $srvDll)) { throw "Built Server DLL not found at $srvDll" }
        }
        Write-Host ("[BUILD] OK ($Target) elapsed=$([math]::Round($buildSw.Elapsed.TotalSeconds, 2))s (noRestore=$canNoRestore)")
    }

    # =========================================================================
    # 3. FAST STATIC GUARDS (<1.5s): ALL 61 XMLs + PE ISOLATION + Math.Clamp
    # =========================================================================
    if (-not $SkipGuards) {
        $guardSw = [System.Diagnostics.Stopwatch]::StartNew()

        # 3a. All XML files well-formedness + manifest %ModDir% references
        $allXml = @(Get-ChildItem -LiteralPath $modRoot -Recurse -Filter '*.xml' -File |
            Where-Object { $_.FullName -notmatch '\\(captures|work|bin|obj|\.git|tests)\\' })
        $xmlErrors = 0
        foreach ($xf in $allXml) {
            try { [void][xml](Get-Content -LiteralPath $xf.FullName -Raw -Encoding UTF8) }
            catch {
                Write-Error "[XML-FAIL] $($xf.FullName): $($_.Exception.Message)"
                $xmlErrors++
            }
        }
        $refCount = 0
        foreach ($manifest in 'filelist.xml', 'PluginInfo.xml') {
            $mp = Join-Path $modRoot $manifest
            [xml]$doc = Get-Content -LiteralPath $mp -Raw -Encoding UTF8
            foreach ($attr in $doc.SelectNodes('//@file | //@assemblypath')) {
                if ($attr.Value -match '^%ModDir%[/\\](.+)$') {
                    $rp = Join-Path $modRoot $Matches[1]
                    if (-not (Test-Path -LiteralPath $rp -PathType Leaf)) {
                        Write-Error "[XML-MISSING] $manifest -> $($attr.Value)"
                        $xmlErrors++
                    } else { $refCount++ }
                }
            }
        }
        if ($xmlErrors -gt 0) { throw "XML guard failed with $xmlErrors error(s)." }

        # 3b. Use the same portable PDB identity and side-specific engine/PE check as release publication.
        $peChecked = 0
        $gameVersion = [version](([xml](Get-Content -LiteralPath (Join-Path $modRoot 'filelist.xml') -Raw)).contentpackage.gameversion)
        if ($cliDll) {
            Assert-VostokDllPdbPair $cliDll ([IO.Path]::ChangeExtension($cliDll, '.pdb')) Client $gameVersion
        }
        if ($srvDll) {
            Assert-VostokDllPdbPair $srvDll ([IO.Path]::ChangeExtension($srvDll, '.pdb')) Server $gameVersion
            $peChecked++
        }

        # 3c. Math.Clamp / MathF.Clamp inverted constant bounds check on changed Source/*.cs lines
        $clampWarnings = [System.Collections.Generic.List[string]]::new()
        $diffLines = @(& git diff --unified=0 -- 'Source/*.cs' 2>$null)
        $curFile = ''
        foreach ($dl in $diffLines) {
            if ($dl -match '^\+\+\+ b/(.+)$') { $curFile = $Matches[1]; continue }
            if ($dl -notmatch '^\+(?!\+\+)') { continue }
            $code = $dl.Substring(1)
            foreach ($m in [regex]::Matches($code, '\b(?:Math|MathF|MathHelper)\.Clamp\s*\([^,]+,\s*([-+]?\d+(?:\.\d+)?)[fFdDmM]?\s*,\s*([-+]?\d+(?:\.\d+)?)[fFdDmM]?\s*\)')) {
                $minV = [double]$m.Groups[1].Value
                $maxV = [double]$m.Groups[2].Value
                if ($minV -gt $maxV) {
                    $clampWarnings.Add("[CLAMP-ERROR] ${curFile}: min ($minV) > max ($maxV) in '$($m.Value)'")
                }
            }
        }
        if ($clampWarnings.Count -gt 0) {
            foreach ($cw in $clampWarnings) { Write-Error $cw }
            throw "Math.Clamp guard failed ($($clampWarnings.Count) inverted bounds)."
        }

        Write-Host ("[GUARDS] PASS: xml=$($allXml.Count) (refs=$refCount), peServerChecked=$peChecked, clampIssues=0 ($([math]::Round($guardSw.Elapsed.TotalSeconds, 2))s)")
    }

    # =========================================================================
    # 4. AUTO INDEX REFRESH (~0.9s; disable with -SkipIndex)
    # =========================================================================
    if (-not $SkipIndex) {
        $idxScript = Join-Path $PSScriptRoot 'vostok-index.ps1'
        if (Test-Path -LiteralPath $idxScript -PathType Leaf) {
            & pwsh -NoProfile -File $idxScript build
            if ($LASTEXITCODE -ne 0) { Write-Warning "[INDEX] vostok-index build exited with $LASTEXITCODE" }
        }
    }

    Write-Host ("[DONE] Total elapsed: $([math]::Round($totalSw.Elapsed.TotalSeconds, 2))s")
} finally {
    Pop-Location
}
