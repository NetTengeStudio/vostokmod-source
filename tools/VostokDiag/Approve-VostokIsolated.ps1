<#
.SYNOPSIS
Launches the isolated muted Barotrauma testbed (D:\_AgentArtifacts\runs\baro_isolated) with ONLY LuaCsForBarotrauma + VostokMod enabled,
so you can click Approve on newly compiled VostokMod DLLs in ~15 seconds without touching your main config_player.xml or active modpack.
#>
param(
    [switch]$CheckOnly,
    [string]$GameRoot = "C:\Steam\steamapps\common\Barotrauma",
    [string]$IsolatedRoot = "D:\_AgentArtifacts\runs\baro_isolated"
)

$ErrorActionPreference = 'Stop'

# 1. Ensure isolated junction testbed exists and stays in sync (never modifies main config_player.xml)
New-Item -ItemType Directory -Path $IsolatedRoot -Force | Out-Null
foreach ($dir in @("Content","Data","DLC","LocalMods","Mods","Submarines","runtimes","x64","x86")) {
    $s = Join-Path $GameRoot $dir
    $d = Join-Path $IsolatedRoot $dir
    if ((Test-Path $s) -and -not (Test-Path $d)) {
        cmd /c mklink /J "`"$d`"" "`"$s`"" | Out-Null
    }
}
Get-ChildItem $GameRoot -File | Where-Object {
    $_.Name -notin @("config_player.xml","serversettings.xml") -and $_.Name -notmatch '^crashreport|^servercrashreport'
} | ForEach-Object {
    $target = Join-Path $IsolatedRoot $_.Name
    if (-not (Test-Path $target) -or $_.LastWriteTimeUtc -gt (Get-Item $target).LastWriteTimeUtc) {
        Copy-Item $_.FullName $target -Force
    }
}

$isoCfg = Join-Path $IsolatedRoot "config_player.xml"
if (-not (Test-Path $isoCfg)) {
    [xml]$cfg = Get-Content (Join-Path $GameRoot "config_player.xml") -Raw -Encoding UTF8
    $cfg.config.graphicssettings.SetAttribute("width", "1280")
    $cfg.config.graphicssettings.SetAttribute("height", "720")
    $cfg.config.graphicssettings.SetAttribute("displaymode", "Windowed")
    $reg = $cfg.config.contentpackages.regularpackages
    $toRemove = @()
    foreach ($n in $reg.ChildNodes) {
        if ($n.Name -eq "package" -and ($n.GetAttribute("path") -match 'СЕВАСТОПЛЬ-13|VostokMod|ВОСТОК-10')) { $toRemove += $n }
    }
    foreach ($n in $toRemove) { [void]$reg.RemoveChild($n) }
    foreach ($pkgPath in @(
        "C:/Users/Admin/AppData/Local/Daedalic Entertainment GmbH/Barotrauma/WorkshopMods/Installed/3278625829/filelist.xml",
        "C:/Users/Admin/AppData/Local/Daedalic Entertainment GmbH/Barotrauma/WorkshopMods/Installed/2776026770/filelist.xml",
        "C:/Users/Admin/AppData/Local/Daedalic Entertainment GmbH/Barotrauma/WorkshopMods/Installed/3821001942/filelist.xml",
        "LocalMods/SCP Decorations/filelist.xml",
        "C:/Users/Admin/AppData/Local/Daedalic Entertainment GmbH/Barotrauma/WorkshopMods/Installed/3837391760/filelist.xml",
        "LocalMods/VostokMod/filelist.xml",
        "LocalMods/ВОСТОК-10/filelist.xml")) {
        $el = $cfg.CreateElement("package")
        $el.SetAttribute("path", $pkgPath)
        [void]$reg.AppendChild($el)
    }
    $cfg.Save($isoCfg)
}

function Show-ApprovalStatus {
    $cDll = Join-Path $GameRoot "LocalMods\VostokMod\Windows\Client\VostokModClient.dll"
    $sDll = Join-Path $GameRoot "LocalMods\VostokMod\Windows\Server\VostokModServer.dll"
    $ap = Join-Path $GameRoot "Data\approvedassemblies.xml"
    $cMd5 = (Get-FileHash $cDll -Algorithm MD5).Hash
    $sMd5 = (Get-FileHash $sDll -Algorithm MD5).Hash
    $cOk = (Test-Path $ap) -and (Select-String -Path $ap -Pattern $cMd5 -Quiet)
    $sOk = (Test-Path $ap) -and (Select-String -Path $ap -Pattern $sMd5 -Quiet)
    Write-Host "Client DLL MD5: $cMd5 -> Approved=$cOk"
    Write-Host "Server DLL MD5: $sMd5 -> Approved=$sOk"
    return ($cOk -and $sOk)
}

$already = Show-ApprovalStatus
if ($CheckOnly) {
    exit ($(if ($already) { 0 } else { 1 }))
}
if ($already) {
    Write-Host "[OK] Current VostokMod Client & Server DLLs are already approved." -ForegroundColor Green
    exit 0
}

Write-Host ""
Write-Host "Launching muted isolated Barotrauma ($IsolatedRoot)..." -ForegroundColor Cyan
Write-Host "Click Approve for VostokMod when the dialog appears, wait for Main Menu, then close the window." -ForegroundColor Yellow

$lastCrash = Join-Path $IsolatedRoot ".last_crash.xml"
if (Test-Path $lastCrash) { Remove-Item $lastCrash -Force -ErrorAction SilentlyContinue }

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = Join-Path $IsolatedRoot "Barotrauma.exe"
$psi.Arguments = "-skipintro"
$psi.WorkingDirectory = $IsolatedRoot
$psi.UseShellExecute = $false
$psi.Environment["VOSTOK_DIAG_MUTE"] = "1"

$proc = [System.Diagnostics.Process]::Start($psi)
$proc.WaitForExit()

Write-Host ""
$okAfter = Show-ApprovalStatus
if ($okAfter) {
    Write-Host "[OK] Both DLLs approved! You can now return to chat for automated live verification." -ForegroundColor Green
    exit 0
} else {
    Write-Host "[WARN] Not approved yet. Make sure you clicked Approve and waited until Main Menu before closing." -ForegroundColor Yellow
    exit 2
}
