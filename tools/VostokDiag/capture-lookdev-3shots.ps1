<#
.SYNOPSIS
Captures 3 close-up live verification frames in Barotrauma (ВОСТОК-10) via InEngineDiagHost:
  1) Walking & running on outdoor snow slope (distinct footprints, HBase caving in to open sky, matte powdery snow)
  2) Close-up on Dome A / roofs (matte powdery edge, no glossy sausage pillow-shading, narrow uneven steel contact)
  3) Polar night with real flashlight/lamp light cone on trampled snow
#>
param(
    [string]$TagPrefix = 'matte_live'
)

$ErrorActionPreference = 'Stop'
$diag = 'C:\Steam\steamapps\common\Barotrauma\LocalMods\VostokMod\tools\VostokDiag\vostok-diag.ps1'

function Call-Diag {
    param([string]$Action, [hashtable]$Params = @{})
    $raw = & $diag $Action @Params
    return ($raw -join "`n") | ConvertFrom-Json
}

$st = Call-Diag 'status'
Write-Output ("STATUS: screen=$($st.screen) inRound=$($st.inRound) sub=$($st.submarine) authority=$($st.authority) snowReady=$($st.snowReady) fieldSynced=$($st.fieldSynced) fieldNodes=$($st.fieldNodes)")

# Unpause automatically if in singleplayer with DebugConsole open!
try { $null = Call-Diag 'scenario' @{ ScenarioAction = 'unpause' } } catch {}

if (-not $st.inRound) {
    Write-Output 'Starting ВОСТОК-10 via quickstart...'
    try { $null = Call-Diag 'scenario' @{ ScenarioAction = 'console'; ScenarioArgs = 'quickstart "ВОСТОК-10"' } } catch {}
    for ($i = 0; $i -lt 45; $i++) {
        Start-Sleep -Seconds 1
        $st = Call-Diag 'status'
        if ($st.inRound -and $st.fieldNodes -gt 0) { break }
    }
    Start-Sleep -Milliseconds 900
    try { $null = Call-Diag 'scenario' @{ ScenarioAction = 'unpause' } } catch {}
    Start-Sleep -Milliseconds 600
}

$null = Call-Diag 'scenario' @{ ScenarioAction = 'console'; ScenarioArgs = 'vostok_snow_debug chain' }
$null = Call-Diag 'scenario' @{ ScenarioAction = 'console'; ScenarioArgs = 'vostok_snow_debug topo off' }
$null = Call-Diag 'scenario' @{ ScenarioAction = 'console'; ScenarioArgs = 'enablecheats' }
$null = Call-Diag 'scenario' @{ ScenarioAction = 'console'; ScenarioArgs = 'godmode' }
try { $null = Call-Diag 'scenario' @{ ScenarioAction = 'unpause' } } catch {}

# Compute frame offset from controlled character
$w = (Call-Diag 'inspect').world
$c0 = ($w.characters | Where-Object { $_.controlled } | Select-Object -First 1)
if (-not $c0 -and $w.characters.Count -gt 0) { $c0 = $w.characters[0] }
$frameX = [double]$c0.worldX - [double]$c0.x * 100.0
$frameY = [double]$c0.worldY - [double]$c0.y * 100.0
Write-Output ("Frame offset: ($frameX, $frameY), char0=($($c0.x), $($c0.y)) indoors=$($c0.indoors)")

# Set clear overcast polar noon
$null = Call-Diag 'scenario' @{ ScenarioAction = 'weather'; ScenarioArgs = 'time 12:00 0' }
Start-Sleep -Milliseconds 300
$null = Call-Diag 'scenario' @{ ScenarioAction = 'weather'; ScenarioArgs = 'set Clear 0' }
Start-Sleep -Milliseconds 400

# Move character onto outdoor snowy slope/deck (find outdoor snow near Dome A or slope)
$domeWorldX = $frameX + 436.0 * 100.0
$domeWorldY = $frameY + ([double]$c0.y + 1.5) * 100.0
$null = Call-Diag 'camera' @{ Mode = 'free'; X = $domeWorldX; Y = $domeWorldY; Zoom = 0.85 }
Start-Sleep -Milliseconds 300
$wDome = (Call-Diag 'inspect').world
$deckSample = $wDome.snowSamples | Where-Object { $_.depth -gt 0.12 -and $_.x -ge 430 -and $_.x -le 445 } | Select-Object -First 1
if ($deckSample) {
    $tx = $frameX + ([double]$deckSample.x + 1.0) * 100.0
    $ty = $frameY + ([double]$deckSample.y + 1.15) * 100.0
    Write-Output ("Teleporting player to outdoor deck: grid=($($deckSample.x), $($deckSample.y)) -> world=($tx, $ty)")
    $null = Call-Diag 'scenario' @{ ScenarioAction = 'teleport_character'; X = $tx; Y = $ty }
    Start-Sleep -Milliseconds 900
}

# --- SHOT 1: Walking & running on outdoor snow (close-up showing distinct footprints & open sky!) ---
$null = Call-Diag 'camera' @{ Mode = 'follow_player'; Zoom = 1.95 }
Start-Sleep -Milliseconds 350
$null = Call-Diag 'scenario' @{ ScenarioAction = 'character_move'; Right = $true; Run = $true; Seconds = 1.8 }
Start-Sleep -Milliseconds 1050
$c1a = Call-Diag 'snap' @{ Tag = "${TagPrefix}_01a_run_mid" }
Start-Sleep -Milliseconds 900
$null = Call-Diag 'camera' @{ Mode = 'follow_player'; Zoom = 1.75 }
Start-Sleep -Milliseconds 250
$c1b = Call-Diag 'snap' @{ Tag = "${TagPrefix}_01b_footprints_trail" }

# --- SHOT 2: Close-up on Dome A roof & outdoor drifts ---
if ($deckSample) {
    $rx = $frameX + 448.0 * 100.0
    $ry = $frameY + ([double]$deckSample.y + 3.8) * 100.0
    $null = Call-Diag 'camera' @{ Mode = 'free'; X = $rx; Y = $ry; Zoom = 1.55 }
    Start-Sleep -Milliseconds 350
}
$c2 = Call-Diag 'snap' @{ Tag = "${TagPrefix}_02_roof_dome_closeup" }

# --- SHOT 3: Polar night with real flashlight/flare light on snow ---
$null = Call-Diag 'scenario' @{ ScenarioAction = 'weather'; ScenarioArgs = 'time 00:00 0' }
Start-Sleep -Milliseconds 350
$null = Call-Diag 'scenario' @{ ScenarioAction = 'weather'; ScenarioArgs = 'set Clear 0' }
$null = Call-Diag 'camera' @{ Mode = 'follow_player'; Zoom = 1.90 }
Start-Sleep -Milliseconds 400
# Give player a lit flare / lantern / flashlight at their feet so real LightMap cone hits the footprints!
try { $null = Call-Diag 'scenario' @{ ScenarioAction = 'console'; ScenarioArgs = 'spawnitem flashlight inventory' } } catch {}
try { $null = Call-Diag 'scenario' @{ ScenarioAction = 'console'; ScenarioArgs = 'spawnitem lantern cursor' } } catch {}
try { $null = Call-Diag 'scenario' @{ ScenarioAction = 'unpause' } } catch {}
Start-Sleep -Milliseconds 800
$c3 = Call-Diag 'snap' @{ Tag = "${TagPrefix}_03_night_light" }

$null = Call-Diag 'scenario' @{ ScenarioAction = 'weather'; ScenarioArgs = 'time 12:00 0' }
$null = Call-Diag 'camera' @{ Mode = 'release' }

@($c1a, $c1b, $c2, $c3) | ForEach-Object {
    Write-Output ("PNG: $($_.framePng) | err=$($_.auditErrors) warn=$($_.auditWarnings)")
}
