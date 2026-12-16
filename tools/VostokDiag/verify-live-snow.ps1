<#
.SYNOPSIS
Automated live snow verification runner for VostokMod via InEngineDiagHost (127.0.0.1).
Captures real in-game GPU frames of ВОСТОК-10 Curved Dome A, 21.6deg Mountain Slope, topology overlay,
live player walking/jumping footprints on outdoor snow, and polar night lighting.
#>
param(
    [string]$TagPrefix = 'live_snow'
)

$ErrorActionPreference = 'Stop'
$diag = 'C:\Steam\steamapps\common\Barotrauma\LocalMods\VostokMod\tools\VostokDiag\vostok-diag.ps1'

function Call-Diag {
    param([string]$Action, [hashtable]$Params = @{})
    $raw = & $diag $Action @Params
    return ($raw -join "`n") | ConvertFrom-Json
}

Write-Output '=== 1. Checking InEngineDiagHost status ==='
$st = Call-Diag 'status'
Write-Output ("screen=$($st.screen) inRound=$($st.inRound) sub=$($st.submarine) authority=$($st.authority) snowReady=$($st.snowReady) fieldSynced=$($st.fieldSynced) topoChains=$($st.topoChains) fieldNodes=$($st.fieldNodes) legacy=$($st.useLegacyRenderer) drawMs=$([math]::Round([double]$st.weatherDrawMs, 3))")
if (-not $st.inRound) {
    throw "Client is not in an active round yet (screen=$($st.screen))."
}

Write-Output '=== 2. Computing Submarine frame offset from /inspect/world ==='
$world = (Call-Diag 'inspect').world
$frameX = 0.0
$frameY = 0.0
$hasFrame = $false
$playerIndoors = $false
if ($world.characters -and $world.characters.Count -gt 0) {
    $c0 = ($world.characters | Where-Object { $_.controlled } | Select-Object -First 1)
    if (-not $c0) { $c0 = $world.characters[0] }
    $frameX = [double]$c0.worldX - [double]$c0.x * 100.0
    $frameY = [double]$c0.worldY - [double]$c0.y * 100.0
    $playerIndoors = [bool]$c0.indoors
    $hasFrame = $true
    Write-Output ("Controlled char: local=($($c0.x), $($c0.y)) world=($($c0.worldX), $($c0.worldY)) indoors=$playerIndoors")
}
Write-Output ("Submarine frame offset: ($frameX, $frameY) resolved=$hasFrame")

$captures = @()

try {
    $null = Call-Diag 'scenario' @{ ScenarioAction = 'console'; ScenarioArgs = 'vostok_snow_debug chain' }
    $null = Call-Diag 'scenario' @{ ScenarioAction = 'console'; ScenarioArgs = 'vostok_snow_debug topo off' }
    # Set clear bright polar noon for daylight captures
    try { $null = Call-Diag 'scenario' @{ ScenarioAction = 'weather'; ScenarioArgs = 'time 12:00 0' } } catch {}
    try { $null = Call-Diag 'scenario' @{ ScenarioAction = 'weather'; ScenarioArgs = 'set Clear 0' } } catch {}
    Start-Sleep -Milliseconds 500

    # 3. Capture Curved Dome A (local X=-54m, Y=-14.5m)
    if ($hasFrame -and $st.submarine -match 'ВОСТОК-10') {
        $dx = $frameX + (-54.0 * 100.0)
        $dy = $frameY + (-14.5 * 100.0)
        $null = Call-Diag 'camera' @{ Mode = 'free'; X = $dx; Y = $dy; Zoom = 1.15 }
        Start-Sleep -Milliseconds 450
        $c1 = Call-Diag 'snap' @{ Tag = "${TagPrefix}_01_dome_a" }
        $captures += [pscustomobject]@{ Name = 'dome_a'; Png = $c1.framePng; Backbuffer = $c1.backbufferPng }

        # Same view with Stage 1 topology overlay ON
        $null = Call-Diag 'scenario' @{ ScenarioAction = 'console'; ScenarioArgs = 'vostok_snow_debug topo on' }
        Start-Sleep -Milliseconds 350
        $c2 = Call-Diag 'snap' @{ Tag = "${TagPrefix}_02_dome_a_topo" }
        $captures += [pscustomobject]@{ Name = 'dome_a_topo'; Png = $c2.framePng; Backbuffer = $c2.backbufferPng }
        $null = Call-Diag 'scenario' @{ ScenarioAction = 'console'; ScenarioArgs = 'vostok_snow_debug topo off' }

        # 4. Capture 21.6deg Mountain Slope (1068..1071, local X=-566m, Y=-19m)
        $mx = $frameX + (-566.0 * 100.0)
        $my = $frameY + (-19.0 * 100.0)
        $null = Call-Diag 'camera' @{ Mode = 'free'; X = $mx; Y = $my; Zoom = 0.95 }
        Start-Sleep -Milliseconds 450
        $c3 = Call-Diag 'snap' @{ Tag = "${TagPrefix}_03_mountain_slope" }
        $captures += [pscustomobject]@{ Name = 'mountain_slope'; Png = $c3.framePng; Backbuffer = $c3.backbufferPng }

        # 5. Teleport player onto outdoor snowy deck right in front of Dome A (local X=-56m, Y=-17.5m) if indoors
        if ($playerIndoors) {
            $tx = $frameX + (-56.0 * 100.0)
            $ty = $frameY + (-17.2 * 100.0)
            Write-Output "Teleporting character to outdoor snowy deck ($tx, $ty)..."
            $null = Call-Diag 'scenario' @{ ScenarioAction = 'teleport_character'; X = $tx; Y = $ty }
            Start-Sleep -Milliseconds 900
        }
    }

    # 6. Follow controlled player, walk + run + jump on real snow, capture footprints & Pass 1!
    $null = Call-Diag 'camera' @{ Mode = 'follow_player'; Zoom = 1.75 }
    Start-Sleep -Milliseconds 300
    $null = Call-Diag 'scenario' @{ ScenarioAction = 'character_move'; Right = $true; Seconds = 2 }
    Start-Sleep -Milliseconds 2200
    $c4 = Call-Diag 'snap' @{ Tag = "${TagPrefix}_04_walk_footprints" }
    $captures += [pscustomobject]@{ Name = 'walk_footprints'; Png = $c4.framePng; Backbuffer = $c4.backbufferPng }

    $null = Call-Diag 'scenario' @{ ScenarioAction = 'character_move'; Left = $true; Run = $true; Jump = $true; Seconds = 1 }
    Start-Sleep -Milliseconds 1400
    $c5 = Call-Diag 'snap' @{ Tag = "${TagPrefix}_05_run_jump" }
    $captures += [pscustomobject]@{ Name = 'run_jump'; Png = $c5.framePng; Backbuffer = $c5.backbufferPng }

    # 7. Polar Night lighting check
    try {
        $null = Call-Diag 'scenario' @{ ScenarioAction = 'weather'; ScenarioArgs = 'time 00:00 0' }
        Start-Sleep -Milliseconds 700
        $c6 = Call-Diag 'snap' @{ Tag = "${TagPrefix}_06_night" }
        $captures += [pscustomobject]@{ Name = 'night'; Png = $c6.framePng; Backbuffer = $c6.backbufferPng }
        $null = Call-Diag 'scenario' @{ ScenarioAction = 'weather'; ScenarioArgs = 'time 12:00 0' }
    } catch {
        Write-Output "Night weather shift skipped: $($_.Exception.Message)"
    }
} finally {
    try { $null = Call-Diag 'scenario' @{ ScenarioAction = 'console'; ScenarioArgs = 'vostok_snow_debug topo off' } } catch {}
    try { $null = Call-Diag 'camera' @{ Mode = 'release' } } catch {}
}

$stEnd = Call-Diag 'status'
Write-Output ("END STATUS: fieldRev=$($stEnd.fieldRevision) particles=$($stEnd.snowParticles) drawMs=$([math]::Round([double]$stEnd.weatherDrawMs, 3))")
Write-Output '=== LIVE CAPTURES COMPLETE ==='
$captures | Format-Table -AutoSize
