#requires -Version 7.2
param()
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/../../..").Path
Set-Location $root
$game='D:\_AgentArtifacts\runs\baro_isolated'
$mod="$game\LocalMods\VostokMod"
$env:GamePath='C:/Steam/steamapps/common/Barotrauma'
$env:SnowRD='0'
$env:DOTNET_CLI_UI_LANGUAGE='en-US'
$run="$game\VostokReview\night-$([guid]::NewGuid().ToString('N'))"
$locks=@()
$backups=@{}
$rc=2
try {
    if (Get-Process Barotrauma,DedicatedServer -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$game\*" }) { throw 'Stand occupied' }
    foreach($d in @($game,"$game\LocalMods",$mod,"$mod\Windows","$mod\Windows\Client","$mod\Windows\Server","$game\VostokReview","$game\Barotrauma.exe")) {
        if ((Get-Item -LiteralPath $d).LinkType) { throw "Unexpected link $d" }
    }
    [void][IO.Directory]::CreateDirectory($run)
    Write-Host "Evidence $run"
    foreach($g in @($game,$env:GamePath)) {
        foreach($f in 'config_player.xml','Data/approvedassemblies.xml') {
            $locks+=[IO.File]::Open("$g/$f",'Open','Read','Read')
        }
    }
    $hashes=@{}
    foreach($p in @('filelist.xml','PluginInfo.xml') + @(Get-ChildItem Content,Shaders -File -Recurse -Include *.mgfxo,*.xml,*.bovmesh | ForEach-Object {[IO.Path]::GetRelativePath($root,$_.FullName)})) {
        $hashes[$p]=(Get-FileHash $p).Hash
        if($hashes[$p] -ne (Get-FileHash "$mod/$p").Hash){throw "Stale $p"}
    }
    if(@($hashes.Keys | Where-Object {$_ -like '*.mgfxo'}).Count -ne 26){throw 'Incomplete MGFX set'}
    $hashes['Barotrauma.dll']=(Get-FileHash "$game/Barotrauma.dll").Hash
    if($hashes['Barotrauma.dll'] -ne (Get-FileHash "$env:GamePath/Barotrauma.dll").Hash){throw 'Engine mismatch'}
    pwsh -NoProfile -File tools/Verify-Vostok.ps1 -Check Both -OutputDirectory "$run/build" | Tee-Object "$run/build.log"
    if($LASTEXITCODE){throw 'Build failed'}
    $build=(Get-ChildItem "$run/build" -Directory -Filter 'vostok-*').FullName
    foreach($side in 'Client','Server') {
        if(!(Select-String -Quiet -LiteralPath "$build/$side.log" -Pattern '^\s*0 Warning\(s\)')) { throw "Warnings in $side" }
        $name="VostokMod$side.dll"
        $src="$build/$side/bin/$name"
        $dst="$mod/Windows/$side/$name"
        if((Get-Item $dst).LinkType){throw "Unsafe target $dst"}
        Copy-Item -LiteralPath $dst -Destination "$run/$name.original"
        $backups[$dst]="$run/$name.original"
        Copy-Item -LiteralPath $src -Destination $dst -Force
        $hashes[$name]=(Get-FileHash $src).Hash
        if($hashes[$name] -ne (Get-FileHash $dst).Hash){throw "Stale $name"}
    }
    $hashes['mvid']=[Reflection.Assembly]::Load([IO.File]::ReadAllBytes("$build/Client/bin/VostokModClient.dll")).ManifestModule.ModuleVersionId.ToString()
    $hashes['base']=git rev-parse HEAD
    foreach($gate in 'Night.ps1','night_capture.py','night_gate.py'){
        $hashes[$gate]=(Get-FileHash "$PSScriptRoot/$gate").Hash
    }
    $hashes | ConvertTo-Json | Set-Content "$run/hashes.json"
    py -3.14 -B -u "$PSScriptRoot/night_capture.py" $run | Tee-Object "$run/live.log"
    if($LASTEXITCODE){throw 'Live fixture failed'}
    py -3.14 -B "$PSScriptRoot/night_gate.py" $run | Tee-Object "$run/result.log"
    $rc=$LASTEXITCODE
    if(!(Select-String -Quiet -LiteralPath "$run/result.log" -Pattern '^RESULT [0-9]+ failed, 0 invalid fixtures$')) { $rc=2 }
} catch {
    $rc=2
    Write-Host "BLOCKER $_"
} finally {
    foreach($f in $locks){$f.Dispose()}
    foreach($dst in $backups.Keys){
        Copy-Item -LiteralPath $backups[$dst] -Destination $dst -Force
        if((Get-FileHash $dst).Hash -ne (Get-FileHash $backups[$dst]).Hash){throw 'Stand restore failed'}
    }
}
exit $rc
