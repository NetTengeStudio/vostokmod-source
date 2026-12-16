<#
.SYNOPSIS
Local loopback client for VostokMod In-Engine Diagnostic Host (127.0.0.1).
Reads Bearer token + port from %LOCALAPPDATA%\Vostok\diag_session.json.
Never launches or closes Barotrauma.

.EXAMPLE
.\vostok-diag.ps1 enable
.\vostok-diag.ps1 status
.\vostok-diag.ps1 audit
.\vostok-diag.ps1 snap -Tag mi8_helipad -FullStages
.\vostok-diag.ps1 seq -Tag walk_check -Frames 12 -Stride 5
.\vostok-diag.ps1 camera -Mode follow_vehicle -Zoom 1.6
.\vostok-diag.ps1 camera -Mode release
.\vostok-diag.ps1 reload
.\vostok-diag.ps1 record-start -Seconds 30
.\vostok-diag.ps1 record-stop
.\vostok-diag.ps1 renderdoc -Tag gpu_frame
#>
param(
    [Parameter(Position = 0, Mandatory = $true)]
    [ValidateSet('enable', 'disable', 'status', 'audit', 'inspect', 'snap', 'seq', 'camera', 'reload', 'record-start', 'record-stop', 'record-status', 'scenario', 'renderdoc')]
    [string]$Action,
    [string]$Tag = 'diag',
    [switch]$FullStages,
    [int]$Frames = 8,
    [int]$Stride = 4,
    [int]$Seconds = 30,
    [string]$Mode = 'free',
    [double]$X = 0,
    [double]$Y = 0,
    [double]$Zoom = 0,
    [int]$ItemId = 0,
    [string]$ScenarioAction = '',
    [string]$ScenarioArgs = '',
    [switch]$Left,
    [switch]$Right,
    [switch]$Run,
    [switch]$Crouch,
    [switch]$Jump,
    [double]$Depth = 0.45,
    [double]$Density = 135
)

$ErrorActionPreference = 'Stop'
$vostokDir = Join-Path $env:LOCALAPPDATA 'Vostok'
$sentinel = Join-Path $vostokDir 'diag.enable'
$sessionFile = Join-Path $vostokDir 'diag_session.json'

if ($Action -eq 'enable') {
    New-Item -ItemType Directory -Path $vostokDir -Force | Out-Null
    Set-Content -Path $sentinel -Value "enabled $(Get-Date -Format o)" -Encoding UTF8
    Write-Output "Diag auto-enable sentinel written: $sentinel"
    Write-Output "In an already running game, run console command: vostok_diag on"
    exit 0
}
if ($Action -eq 'disable') {
    if (Test-Path $sentinel) { Remove-Item $sentinel -Force }
    Write-Output "Diag auto-enable sentinel removed. Run 'vostok_diag off' in-game to close active listener."
    exit 0
}

if (-not (Test-Path $sessionFile)) {
    Write-Error "No active diagnostic session at $sessionFile. Activate in Barotrauma console with 'vostok_diag on' (or enable via '.\vostok-diag.ps1 enable' before starting round)."
    exit 2
}

$session = Get-Content $sessionFile -Raw | ConvertFrom-Json
if ($session.pid -and -not (Get-Process -Id ([int]$session.pid) -ErrorAction SilentlyContinue)) {
    Remove-Item $sessionFile -Force -ErrorAction SilentlyContinue
    Write-Error "Removed stale diag_session.json (Barotrauma PID $($session.pid) is no longer running). Start Barotrauma and enter a round."
    exit 2
}
$baseUrl = "http://$($session.host):$($session.port)"
$headers = @{ Authorization = "Bearer $($session.token)" }

function Invoke-Diag([string]$Method, [string]$Path, [hashtable]$Body = @{}) {
    $json = $Body | ConvertTo-Json -Depth 6 -Compress
    $resp = Invoke-RestMethod -Method $Method -Uri ($baseUrl + $Path) -Headers $headers -ContentType 'application/json' -Body $json -TimeoutSec 30
    $resp | ConvertTo-Json -Depth 8
}

switch ($Action) {
    'status'        { Invoke-Diag 'GET'  '/status' }
    'audit'         { Invoke-Diag 'POST' '/audit' }
    'inspect'       { Invoke-Diag 'POST' '/inspect/world' }
    'snap'          { Invoke-Diag 'POST' '/capture/frame' @{ tag = $Tag; fullStages = [bool]$FullStages } }
    'seq'           { Invoke-Diag 'POST' '/capture/sequence' @{ tag = $Tag; frames = $Frames; stride = $Stride; fullStages = [bool]$FullStages } }
    'camera'        { Invoke-Diag 'POST' '/camera' @{ mode = $Mode; x = $X; y = $Y; zoom = $Zoom; itemId = $ItemId } }
    'reload'        { Invoke-Diag 'POST' '/reload/shaders' }
    'record-start'  { Invoke-Diag 'POST' '/record/start' @{ seconds = $Seconds } }
    'record-stop'   { Invoke-Diag 'POST' '/record/stop' }
    'record-status' { Invoke-Diag 'POST' '/record/status' }
    'renderdoc'     { Invoke-Diag 'POST' '/renderdoc/capture' @{ frames = [Math]::Max(1, $Frames); tag = $Tag } }
    'scenario'      {
        Invoke-Diag 'POST' '/scenario/run' @{
            action = $ScenarioAction; args = $ScenarioArgs; seconds = $Seconds
            left = [bool]$Left; right = [bool]$Right; run = [bool]$Run; crouch = [bool]$Crouch; jump = [bool]$Jump
            x = $X; y = $Y; depth = $Depth; density = $Density
        }
    }
}
