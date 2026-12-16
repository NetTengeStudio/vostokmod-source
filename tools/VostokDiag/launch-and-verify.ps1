<#
.SYNOPSIS
Hands-free launcher & automated live MP snow verification for VostokMod.
Launches DedicatedServer + Barotrauma via Steam, waits for InEngineDiagHost (127.0.0.1:47921),
connects to 127.0.0.1:27025, starts the ВОСТОК-10 round via debug console, and runs verify-live-snow.ps1.

Note: After rebuilding VostokModClient.dll, Barotrauma requires a one-time manual click on
"Approve" in its Plugin Approval dialog (ApprovedAssemblies). Once approved for the current DLL hash,
all subsequent runs (including shader hot-reloads via `vostok-diag.ps1 reload`) are 100% hands-free.
#>
param(
    [switch]$Windowed,
    [int]$TimeoutSeconds = 120,
    [string]$TagPrefix = 'live_snow'
)

$ErrorActionPreference = 'Stop'
$gameDir  = 'C:\Steam\steamapps\common\Barotrauma'
$steamExe = 'C:\Steam\steam.exe'
$diagDir  = 'C:\Steam\steamapps\common\Barotrauma\LocalMods\VostokMod\tools\VostokDiag'
$diag     = Join-Path $diagDir 'vostok-diag.ps1'
$verify   = Join-Path $diagDir 'verify-live-snow.ps1'
$vostokDir = Join-Path $env:LOCALAPPDATA 'Vostok'
$sentinel  = Join-Path $vostokDir 'diag.enable'
$sessionFile = Join-Path $vostokDir 'diag_session.json'

function Call-Diag {
    param([string[]]$ArgsList)
    # Array splatting passes '-Name' as a positional string, so bind named parameters through a hashtable.
    $action = $ArgsList[0]
    $named = @{}
    for ($i = 1; $i -lt $ArgsList.Count; $i += 2) {
        $named[$ArgsList[$i].TrimStart('-')] = $ArgsList[$i + 1]
    }
    $raw = & $diag $action @named
    return ($raw -join "`n") | ConvertFrom-Json
}

# 1. Ensure clean state & enable InEngineDiagHost sentinel
Get-Process -Name 'Barotrauma','DedicatedServer' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1
New-Item -ItemType Directory -Path $vostokDir -Force | Out-Null
if (-not (Test-Path $sentinel)) { Set-Content -Path $sentinel -Value "enabled $(Get-Date -Format o)" -Encoding UTF8 }
if (Test-Path $sessionFile) { Remove-Item $sessionFile -Force }

# Optional: switch config_player.xml to Windowed 1280x720 so remote desktop tools (RuDesktop) stay responsive
if ($Windowed) {
    $cfgPath = Join-Path $gameDir 'config_player.xml'
    if (Test-Path $cfgPath) {
        $xml = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8
        $xml = $xml -replace 'displaymode="[^"]+"', 'displaymode="Windowed"'
        $xml = $xml -replace 'width="\d+"', 'width="1280"'
        $xml = $xml -replace 'height="\d+"', 'height="720"'
        Set-Content -LiteralPath $cfgPath -Value $xml -Encoding UTF8
        Write-Output "Switched config_player.xml to Windowed 1280x720 for remote desktop compatibility."
    }
}

# 2. Launch DedicatedServer on default port 127.0.0.1:27015
Write-Output 'Starting DedicatedServer.exe on 127.0.0.1:27015...'
$srv = Start-Process -FilePath (Join-Path $gameDir 'DedicatedServer.exe') `
    -WorkingDirectory $gameDir `
    -WindowStyle Minimized `
    -ArgumentList @('-name', 'VostokLiveTest', '-port', '27015', '-queryport', '27016', '-public', 'False', '-nopassword', '-maxplayers', '4', '-simpleio') `
    -PassThru

try {
    # 3. Launch Barotrauma via Steam (official CLI; startlocalmptestsession 1 joins local DedicatedServer cleanly)
    Write-Output 'Launching Barotrauma via Steam (-applaunch 602960 -skipintro)...'
    & $steamExe -applaunch 602960 -skipintro

    # 4. Wait for InEngineDiagHost session
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $st = $null
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $sessionFile) {
            try {
                $st = Call-Diag @('status')
                if ($st.ok) { break }
            } catch {}
        }
        Start-Sleep -Seconds 2
    }
    if (-not $st -or -not $st.ok) {
        throw "Timed out waiting for InEngineDiagHost ($TimeoutSeconds s). If VostokModClient.dll was just rebuilt, approve it once in Barotrauma's UI."
    }
    Write-Output ("InEngineDiagHost ONLINE: pid=$($st.pid) screen=$($st.screen) mvid=$($st.mvid)")

    # 5. Wait for auto-connect (-connect CLI flag) or trigger startlocalmptestsession 1 to reach NetLobbyScreen, then select ВОСТОК-10 and start round
    if (-not $st.inRound) {
        Start-Sleep -Seconds 2
        $st = Call-Diag @('status')
        if ($st.screen -eq 'MainMenuScreen' -and $st.authority) {
            Write-Output 'Triggering startlocalmptestsession 1 from MainMenuScreen...'
            $null = Call-Diag @('scenario', '-ScenarioAction', 'console', '-ScenarioArgs', 'startlocalmptestsession 1')
        }
        Write-Output 'Waiting for client connection to reach NetLobbyScreen...'
        $connDeadline = (Get-Date).AddSeconds(45)
        while ((Get-Date) -lt $connDeadline) {
            Start-Sleep -Seconds 2
            $st = Call-Diag @('status')
            if ($st.screen -eq 'NetLobbyScreen' -or $st.inRound) { break }
        }
        if ($st.screen -eq 'NetLobbyScreen') {
            Write-Output 'In NetLobbyScreen -> selecting ВОСТОК-10 and starting round...'
            $null = Call-Diag @('scenario', '-ScenarioAction', 'console', '-ScenarioArgs', 'sub "ВОСТОК-10"')
            Start-Sleep -Milliseconds 500
            $null = Call-Diag @('scenario', '-ScenarioAction', 'console', '-ScenarioArgs', 'start')
        }
        $roundDeadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $roundDeadline) {
            Start-Sleep -Seconds 2
            $st = Call-Diag @('status')
            if ($st.inRound -and $st.snowReady) { break }
        }
    }

    if (-not $st.inRound) {
        throw "Client did not enter round in time (current screen=$($st.screen))."
    }

    # Wait briefly for 6-byte SnowField snapshot sync
    Start-Sleep -Seconds 2
    Write-Output 'Running automated live snow verification captures...'
    & $verify -TagPrefix $TagPrefix
}
catch {
    Write-Error $_
    throw
}
