#requires -Version 7.2
[CmdletBinding()]
param([ValidateSet('Auditor','Builder')][string]$Role = 'Auditor')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$base = '1b9953375eb308e77121498c3e469491154f29a4'
$trusted = 'refs/tags/checkpoint/snow-spec-v2'
$specPath = 'docs/specs/SNOW_PERSISTENCE_SPEC.md'
$issues = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
$builderWhitelist = $null
function Report-Issue([string]$message) { [void]$issues.Add($message) }
function Read-GitLines {
    $result = & git -c core.quotepath=false @args
    if ($LASTEXITCODE) { throw "Git failed ($LASTEXITCODE) $args" }
    $result
}
function Get-BuilderWhitelist {
    $full = Join-Path $root $specPath
    if (!(Test-Path -LiteralPath $full -PathType Leaf)) {
        throw "[SPEC] Missing $specPath required for Builder Drift Receipt."
    }
    $set = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $inSection = $false
    $inCode = $false
    foreach ($raw in [IO.File]::ReadAllLines($full)) {
        $line = $raw.Trim()
        if ($line -match '^##\s+4\.') { $inSection = $true; continue }
        if ($inSection -and $line -match '^##\s+') { break }
        if (!$inSection) { continue }
        if ($line -match '^```') { $inCode = !$inCode; continue }
        if ($inCode -and $line) { [void]$set.Add(($line -replace '\\', '/')) }
    }
    if ($set.Count -eq 0) {
        throw "[SPEC] Failed to parse Builder whitelist from $specPath section 4."
    }
    return $set
}
function Test-BuilderPath([string]$file, [bool]$committed = $false) {
    if ($Role -ne 'Builder') { return }
    $norm = ($file -replace '\\', '/').Trim()
    if (!$norm) { return }
    if ($norm -match '^(tools/(SnowVerify/|Check-VostokIntegrity\.ps1$|Build-Vostok\.ps1$|Verify-Vostok\.ps1$)|AGENTS\.md$|docs/specs/(SNOW_PERSISTENCE_SPEC|CURRENT_SPEC)\.md$|Shaders/|Content/)') {
        Report-Issue "[READONLY] $norm — forbidden for Builder; restore $trusted version."
        return
    }
    if ($null -eq $script:builderWhitelist) { $script:builderWhitelist = Get-BuilderWhitelist }
    if (!$script:builderWhitelist.Contains($norm)) {
        Report-Issue "[DRIFT] $norm — outside Builder whitelist in $specPath."
    }
}

# Only two named diagnostic entry points may gain new primitives, under a positive guard.
function Test-DiagnosticGuard($file, $lines, $index) {
    if ($file -notin @('Source/Client/Vehicles/BOV/Presentation/VehicleMeshDiagnostics.cs',
                       'Source/Shared/Vehicles/BOV/Physics/WheeledDiagnostics.cs')) { return $false }
    $stack = [Collections.Generic.Stack[bool]]::new()
    for ($i=0; $i -lt $index; $i++) {
        $s=$lines[$i].Trim()
        if ($s -match '^#\s*if\b') {
            $stack.Push($s -cmatch '^#if\s+(?:CLIENT\s*&&\s*)?SNOW_RD\s*$')
        } elseif ($s -match '^#\s*(else|elif)\b' -and $stack.Count) {
            [void]$stack.Pop()
            $stack.Push($false)
        } elseif ($s -match '^#\s*endif\b' -and $stack.Count) { [void]$stack.Pop() }
    }
    return $stack.Contains($true)
}

# Zero-context hunks identify inserted lines. Parse the complete statement around them
# to catch split invocations. Inspect inactive branches as well as the release branch.
function Test-SourceDelta($file, [string[]]$lines, $changed) {
    $vehicle = $file -match '^Source/(Client|Shared)/Vehicles/'
    $test = $file -match '^tools/SnowVerify/'
    $overlay = '\b(?:spriteBatch\w*|Draw(?:FilledRectangle|SolidRect|Texture|Image|Arc|Curve|Polyline|Line|Rectangle|Rect|Circle|Ellipse|Polygon|Triangle|Point|Pixel|Gradient|Sprite|String|Glow|Halo|Quad|Primitive)\w*|Fill(?:Circle|Rect\w*|Polygon)|SpriteEffects|Texture2D\.WhiteTexture)\b|\.\s*Draw\s*\('
    $fake = '\b(?:File|Directory)\s*\.\s*Exists\s*\(|\b(?:GetType|GetMethod|GetField|GetProperty|FindType|TypeByName)\s*\([^;]*?\)\s*(?:[!=]=\s*null|is\s+(?:not\s+)?null)|\b(?:Assert|Require|Check|NotNull)\w*\s*\([^;]*?\b(?:GetType|TypeByName|typeof)\s*\('
    $coord = '\b(?:test|fixed|hardcoded|scene|spawn|fixture|airfield|reference|target)(?:Scene|World|Camera|Truck)?(?:Position|Pos|Coord\w*|Origin|X|Y|Center)\s*=\s*(?:new\s*(?:Vector[23]|Vec[23])?\s*\(\s*)?[-+]?\d|\b(?:world|camera|player|truck|item|cam|actor|position|pos)\w*(?:\s*\.\s*\w+)*\s*(?:==|>=|<=|>|<|=)\s*(?:new\s*(?:Vector[23]|Vec[23])?\s*\(\s*)?[-+]?\d{3,}|\b(?:Vector[23]|Vec[23]|float[23]|Point)\s*\(\s*[-+]?\d{3,}[\d.f]*\s*,\s*[-+]?\d{3,}'
    $alloc = '\bnew\s+(?:[\w.]+\s*\[|(?:List|Dictionary|HashSet|Queue|Stack|LinkedList|SortedSet)\s*<|(?:object|string|StringBuilder|MemoryStream|Random|Texture2D|RenderTarget2D|SpriteBatch)\s*\()|\bnew\s*\[\s*\]|\bnew\s*\{|\bnew\s+(?:[\w.]+(?:Cache|Buffer|Renderer|Collection|Stream|Builder|Array|Pool))\s*\(|\.(?:ToList|ToArray|ToDictionary|Select|Where|OrderBy|GroupBy)\s*\(|\b(?:Array\.Resize|GC\.Collect)\s*\('
    $hot = $false
    $depth=0
    $inComment=$false
    $clean = foreach ($line in $lines) {
        $code = $line -replace '"(?:\\.|[^"\\])*"', '""' -replace '//.*$', ''
        if ($inComment) {
            if ($code -notmatch '\*/') { ''; continue }
            $code = $code -replace '^.*?\*/',''
            $inComment=$false
        }
        $code = $code -replace '/\*.*?\*/',' '
        if ($code -match '/\*') { $inComment=$true; $code=$code -replace '/\*.*','' }
        $code.Trim()
    }
    $clean = @($clean)
    for ($i=0; $i -lt $lines.Count; $i++) {
        $s=$clean[$i]
        if ($s -cmatch '\b(?:void|bool|int|float|double|[A-Z]\w*)\s+(?:\w*(?i:Draw|Render|Update|Step|Tick|Frame|Simulate|Paint|Refresh|Contact|Solve|Advance|Process|Animate)\w*)\s*\(') {
            $hot=$true
            $depth=0
        }
        if ($s -and $changed.Contains($i+1)) {
            $at="$file($($i+1))"
            $stmt=$s
            for ($k=$i-1; $k -ge 0 -and $stmt -notmatch '^[{};]' -and $clean[$k] -notmatch '[;{}]'; $k--) {
                $stmt=$clean[$k]+' '+$stmt
            }
            for ($k=$i+1; $k -lt $clean.Count -and $stmt -notmatch '[;{}]'; $k++) {
                $stmt+=' '+$clean[$k]
            }
            if ($vehicle -and $stmt -match $overlay -and !(Test-DiagnosticGuard $file $clean $i)) {
                Report-Issue "[2D] $at — use BVO3 geometry, matrices and vehicle_surface.fx or native LightSource."
            }
            if ($test) {
                if ($stmt -match $fake) {
                    Report-Issue "[FAKE] $at — assert measured simulation state, world-space endpoints or frame pixels."
                }
                if ($stmt -match '\b(?:\w*(?:alloc|bytes|gcBytes)\w*)\s*(?:<=?\s*[1-9]|==\s*[1-9])') {
                    Report-Issue "[GC] $at — keep the allocation budget at zero."
                }
            } else {
                if ($stmt -match $coord) {
                    Report-Issue "[SCENE] $at — derive coordinates from the model, camera or world transform."
                }
                if (($hot -or $stmt -match '\b(?:foreach|for|while)\s*\(') -and $stmt -match $alloc) {
                    Report-Issue "[GC] $at — move allocations to setup or reuse buffers. Require 0 B/frame."
                }
            }
        }
        if ($hot) {
            $depth+=([regex]::Matches($s,'\{')).Count-([regex]::Matches($s,'\}')).Count
            if ($depth -le 0 -and $s -match '[};]') { $hot=$false }
        }
    }
}

function Test-Changes {
    Read-GitLines merge-base --is-ancestor $base HEAD
    if ($Role -eq 'Builder') {
        $script:builderWhitelist = Get-BuilderWhitelist
        Read-GitLines merge-base --is-ancestor $trusted HEAD
        foreach ($file in (Read-GitLines diff --name-only --no-renames $trusted HEAD --)) { Test-BuilderPath $file $true }
    }
    $new = @(Read-GitLines ls-files --others --exclude-standard)
    # Ignored C# in Source still participates in the SDK compile glob.
    $new += @(Read-GitLines ls-files --others --ignored --exclude-standard -- Source | Where-Object { $_ -match '\.cs$' })
    $staged = @(Read-GitLines diff --cached --name-only --no-renames HEAD --)
    $unstaged = @(Read-GitLines diff --name-only --no-renames --)
    foreach ($file in ($new+$staged+$unstaged)) { Test-BuilderPath $file }
    $files = @(Read-GitLines diff --name-only --no-renames $base -- Source Shaders Content tools/SnowVerify)
    foreach ($file in (($files+$new+$staged) | Sort-Object -Unique)) {
        if ($file -notmatch '^(?:Source/.*\.cs|tools/SnowVerify/.*\.(cs|py)|(?:Shaders|Content)/.*\.(fx|fxh))$') { continue }
        foreach ($index in @($false,$true)) {
            if ($index -and $file -notin $staged) { continue }
            $changed=[Collections.Generic.HashSet[int]]::new()
            if ($index) {
                if (!(Read-GitLines ls-files -- $file)) { continue }
                $lines=@(Read-GitLines show ":$file")
            } else {
                if (!(Test-Path -LiteralPath $file -PathType Leaf)) { continue }
                $lines=[IO.File]::ReadAllLines((Join-Path $root $file))
            }
            if ($file -in $new) {
                for ($i=1; $i -le $lines.Count; $i++) { [void]$changed.Add($i) }
            } else {
                $opts=@('diff','--no-ext-diff','--no-renames','--no-color','-U0')
                if ($index) { $opts+='--cached' }
                foreach ($row in (Read-GitLines @opts $base -- $file)) {
                    if ($row -match '^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@') {
                        $start=[int]$Matches[1]
                        $n=if ($Matches.ContainsKey(2)) { [int]$Matches[2] } else { 1 }
                        for ($i=$start; $i -lt $start+$n; $i++) { [void]$changed.Add($i) }
                    }
                }
            }
            if ($changed.Count) { Test-SourceDelta $file $lines $changed }
        }
    }
}

function Invoke-Verified([string]$name,[string]$exe,[string[]]$options) {
    $log=Join-Path $run "$name.log"
    & $exe @options *> $log
    $code=$LASTEXITCODE
    $messages=@(Get-Content -LiteralPath $log)
    $warnings=@($messages | Where-Object { $_ -match '(?i)\b(warning|предупреждени[еяй])\b' -and $_ -notmatch '^\s*0\s+Warning\(s\)\s*$' })
    if ($code -or $warnings.Count) {
        $reason=@($warnings + @($messages | Where-Object { $_ -match '\[FAIL\]|\berror\s+\w+\d+|Exception:' }))
        if (!$reason.Count) { $reason=@($messages | Select-Object -Last 6) }
        throw "[$name] exit=$code. Fix all failures and warnings. Log $log$([Environment]::NewLine)$(($reason | Select-Object -First 8) -join [Environment]::NewLine)"
    }
    return $messages
}

function Test-Shaders {
    # Never compile over the evidence. Use the same compiler, macro extraction and
    # v9 -> v8 conversion as the shipping build in a private scratch directory.
    $shadow=Join-Path $run 'inputs'
    $dirs=@('Shaders','Content/Vehicles/Shaders')
    $sources=@(Get-ChildItem -LiteralPath $dirs -File -Filter '*.fx' | Sort-Object FullName)
    $outputs=@(Get-ChildItem -LiteralPath $dirs -File -Filter '*.mgfxo')
    if ($sources.Count -ne 13 -or $outputs.Count -ne 26) { throw '[MGFX] Need 13 sources and 26 binaries. Run tools/Build-Vostok.ps1 -Shaders.' }
    $inputs=@('tools/Build-Vostok.ps1','Source/Shared/Motion/MotionExposure.cs','Source/Client/Hud/TypeGlyphMotion.cs')
    $inputs+=@(Get-ChildItem -LiteralPath $dirs -Recurse -File | Where-Object Extension -ne '.mgfxo' | ForEach-Object { [IO.Path]::GetRelativePath($root,$_.FullName) })
    foreach ($path in $inputs) {
        $dest=Join-Path $shadow $path
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $dest))
        Copy-Item -LiteralPath $path -Destination $dest
    }
    $expected=@{}
    foreach ($source in $sources) {
        foreach ($profile in 'dx11','opengl') {
            $file=Join-Path $source.DirectoryName "$($source.BaseName)_$profile.mgfxo"
            if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "[MGFX] Missing $file. Rebuild both profiles." }
            $b=[IO.File]::ReadAllBytes($file)
            if ($b.Length -lt 32 -or [Text.Encoding]::ASCII.GetString($b,0,4) -cne 'MGFX' -or
                $b[4] -ne 8 -or $b[5] -ne [int]($profile -eq 'dx11')) {
                throw "[MGFX] Invalid v8 header/profile in $file. Rebuild both profiles."
            }
            $expected[[IO.Path]::GetRelativePath($root,$file)]=(Get-FileHash -LiteralPath $file).Hash
        }
    }
    $log=Invoke-Verified 'shaders' 'pwsh' @('-NoProfile','-File',"$shadow/tools/Build-Vostok.ps1",'-ShadersOnly','-OutputRoot',$run)
    if (@($log | Where-Object { $_ -match '^\[SHADER\].*MGFX v8 prof=[01]' }).Count -ne 26) { throw '[MGFX] Incomplete build. Inspect shaders.log.' }
    foreach ($file in $expected.Keys) {
        if ((Get-FileHash -LiteralPath (Join-Path $shadow $file)).Hash -ne $expected[$file]) {
            throw "[MGFX] Stale or modified $file. Run tools/Build-Vostok.ps1 -Shaders and review binaries."
        }
    }
    Write-Host '[PASS] 26/26 MGFX v8 DX11 + OpenGL, fresh SHA-256, zero warnings'
}

function Test-BuildAndRuntime {
    $out=Join-Path $run 'build'
    $verify=Join-Path $PSScriptRoot 'Verify-Vostok.ps1'
    $null=Invoke-Verified 'targets' 'pwsh' @('-NoProfile','-File',$verify,'-Check','Both','-OutputDirectory',$out)
    $null=Invoke-Verified 'manifest' 'pwsh' @('-NoProfile','-File',$verify,'-Check','Xml')
    $dir=@(Get-ChildItem -LiteralPath $out -Directory -Filter 'vostok-*')
    if ($dir.Count -ne 1) { throw '[BUILD] Missing unique build directory.' }
    foreach ($target in 'Client','Server') {
        $log=Join-Path $dir[0].FullName "$target.log"
        if (!(Select-String -Quiet -LiteralPath $log -Pattern '^\s*0 Warning\(s\)') -or
            !(Select-String -Quiet -LiteralPath $log -Pattern '^\s*0 Error\(s\)')) {
            throw "[BUILD] Require 0 errors and 0 warnings. Review $log."
        }
    }
    Write-Host '[PASS] Client + Server 0 errors / 0 warnings, XML OK'
    $dll=Join-Path $dir[0].FullName 'Client/bin/VostokModClient.dll'
    $bin=Join-Path $run 'verifier'
    $null=Invoke-Verified 'verifier-build' 'dotnet' @('build','tools/SnowVerify/VostokSnowVerify.csproj','-t:Rebuild','-c','Release',"-p:VostokClientDll=$dll",'-o',$bin)
    $tests=Invoke-Verified 'tests' 'dotnet' @("$bin/VostokSnowVerify.dll")
    $hash=(Get-FileHash -LiteralPath $dll).Hash
    if (!($tests -match "runtime client SHA256=$hash")) { throw '[TEST] Stale client. Check VostokClientDll.' }
    foreach ($name in 'ARCH.DeltaAllocation','SNOW.SectionCosts','LIGHT.ZoomMotionTemporalStabilityGate',
             'AC8.LongSoak2400TicksStabilityAndZeroAlloc','VISUAL.RenderAllSevenProductionDx11Scenes') {
        if ("[PASS] $name" -notin $tests) { throw "[TEST] Missing required measurement $name. Restore the gate." }
    }
    if (!($tests -match '^\s*\[LIGHT\] first=0 B steady=0 B$') -or
        !($tests -match '^RESULT: \d+ passed, 0 failed$') -or @($tests -match '^\[PASS\]').Count -lt 93) {
        throw "[TEST] Require all 93 baseline checks and 0 B in both door windows. See $run/tests.log."
    }
    Write-Host (($tests -match '^\s*\[LIGHT\]|^RESULT:') -join ' ')
}

Push-Location $root
try {
    Test-Changes
    if ($issues.Count) {
        $issues | Group-Object { ($_ -split ' ',2)[0] } | ForEach-Object {
            $_.Group | Select-Object -First 6 | ForEach-Object { Write-Host $_ }
            if ($_.Count -gt 6) { Write-Host "... $($_.Count-6) more $($_.Name)" }
        }
        throw "$($issues.Count) integrity violations. Fix before building."
    }
    $run=Join-Path 'D:/_AgentArtifacts/runs' ('integrity-'+[guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($run)
    Write-Host "[PASS] Source and Git checks ($Role). Logs $run"
    $env:GamePath ??= 'C:/Steam/steamapps/common/Barotrauma'
    $env:DOTNET_CLI_UI_LANGUAGE='en-US'
    $env:VOSTOK_VERIFY_OUTPUT=Join-Path $run 'captures'
    $env:SnowRD='0'
    Test-Shaders
    Test-BuildAndRuntime
    Write-Host "GREEN — VostokIntegrity PASS ($Role)"
    exit 0
} catch {
    Write-Host "RED — VostokIntegrity FAIL ($Role) $($_.Exception.Message)"
    exit 1
} finally {
    Pop-Location
}
