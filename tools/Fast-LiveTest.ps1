#requires -Version 7.2
<#
.SYNOPSIS
Fast ~15s isolated live test wrapper over Barotrauma's Tools/run_isolated_game.ps1 + VostokDiag.
Supports 2-second shader lookdev loop (-ShaderLoop) without restarting the game.

.EXAMPLE
pwsh -File tools/Fast-LiveTest.ps1 -Action start -QuickStart "ВОСТОК-10"
pwsh -File tools/Fast-LiveTest.ps1 -Action shader-loop -ShaderFilter snow -Tag snow_check
pwsh -File tools/Fast-LiveTest.ps1 -Action preset -Preset light_night -Tag night_check
pwsh -File tools/Fast-LiveTest.ps1 -Action stop
#>
[CmdletBinding()]
param(
    [ValidateSet('start', 'stop', 'status', 'shader-loop', 'preset', 'snap')]
    [string]$Action = 'status',
    [string]$QuickStart = 'ВОСТОК-10',
    [ValidateSet('slope_blizzard', 'k4310_test', 'light_night', 'clear_day')]
    [string]$Preset = 'slope_blizzard',
    [string]$ShaderFilter = '',
    [ValidateSet('Both', 'DirectX_11', 'OpenGL')]
    [string]$ShaderProfile = 'DirectX_11',
    [string]$Tag = 'fast_check',
    [string]$Box = 'D:\_AgentArtifacts\runs\baro_isolated',
    [string]$GamePath = $(if ($env:GamePath) { $env:GamePath } else { 'C:\Steam\steamapps\common\Barotrauma' }),
    [switch]$FullStages
)

$ErrorActionPreference = 'Stop'
$modRoot = Split-Path -Parent $PSScriptRoot
$isoScript = Join-Path $GamePath 'Tools\run_isolated_game.ps1'
$fastBuild = Join-Path $PSScriptRoot 'Fast-Vostok.ps1'

if (-not (Test-Path -LiteralPath $isoScript -PathType Leaf)) {
    throw "Isolated runner not found at $isoScript"
}

function Invoke-BoxDiag {
    param([string]$Endpoint, [hashtable]$Body = @{})
    $sessionFile = Join-Path $Box 'diag_session.json'
    if (-not (Test-Path -LiteralPath $sessionFile -PathType Leaf)) {
        throw "No active box diag session at $sessionFile. Run: pwsh -File tools/Fast-LiveTest.ps1 -Action start"
    }
    $sess = Get-Content -LiteralPath $sessionFile -Raw | ConvertFrom-Json
    $uri = "http://127.0.0.1:$($sess.port)$Endpoint"
    $headers = @{ Authorization = "Bearer $($sess.token)" }
    $json = $Body | ConvertTo-Json -Depth 6 -Compress
    return Invoke-RestMethod -Method Post -Uri $uri -Headers $headers -ContentType 'application/json' -Body $json -TimeoutSec 30
}

switch ($Action) {
    'start' {
        & $isoScript -Action start -Box $Box -QuickStart $QuickStart -WaitSeconds 45
    }
    'stop' {
        & $isoScript -Action stop -Box $Box
    }
    'status' {
        & $isoScript -Action status -Box $Box
    }
    'shader-loop' {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $fbArgs = @('-NoProfile', '-File', $fastBuild, '-ShadersOnly', '-ShaderProfile', $ShaderProfile, '-Deploy')
        if (-not [string]::IsNullOrWhiteSpace($ShaderFilter)) { $fbArgs += @('-ShaderFilter', $ShaderFilter) }
        & pwsh @fbArgs
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        $rel = Invoke-BoxDiag -Endpoint '/reload/shaders'
        Write-Host ("[RELOAD] " + ($rel | ConvertTo-Json -Compress))
        Start-Sleep -Milliseconds 150
        $cap = Invoke-BoxDiag -Endpoint '/capture/frame' -Body @{ tag = $Tag; fullStages = [bool]$FullStages }
        Write-Host ("[SNAP] " + ($cap | ConvertTo-Json -Compress))
        Write-Host ("[SHADER-LOOP] Completed in $([math]::Round($sw.Elapsed.TotalSeconds, 2))s")
    }
    'preset' {
        $cmds = switch ($Preset) {
            'slope_blizzard' { @('enablecheats', 'vostok_weather blizzard', 'vostok_time 14') }
            'k4310_test'     { @('enablecheats', 'vostok_weather clear', 'vostok_time 12') }
            'light_night'    { @('enablecheats', 'vostok_weather clear', 'vostok_time 1') }
            'clear_day'      { @('enablecheats', 'vostok_weather clear', 'vostok_time 12') }
        }
        foreach ($c in $cmds) {
            $res = Invoke-BoxDiag -Endpoint '/scenario/run' -Body @{ action = 'console'; args = $c }
            Write-Host ("[CMD] $c -> " + ($res | ConvertTo-Json -Compress))
            Start-Sleep -Milliseconds 150
        }
        $cap = Invoke-BoxDiag -Endpoint '/capture/frame' -Body @{ tag = "${Preset}_${Tag}"; fullStages = [bool]$FullStages }
        Write-Host ("[SNAP] " + ($cap | ConvertTo-Json -Compress))
    }
    'snap' {
        $cap = Invoke-BoxDiag -Endpoint '/capture/frame' -Body @{ tag = $Tag; fullStages = [bool]$FullStages }
        Write-Host ($cap | ConvertTo-Json -Depth 5)
    }
}
