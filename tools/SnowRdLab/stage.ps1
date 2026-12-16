param([string]$Run="D:/_AgentArtifacts/runs/baro_isolated/VostokReview/snow_rd")
$ErrorActionPreference='Stop'
$env:GamePath='C:/Steam/steamapps/common/Barotrauma'
$env:SnowRD='1'
$iso='D:/_AgentArtifacts/runs/baro_isolated/LocalMods/VostokMod'
dotnet build tools/Build/Client/VostokModClient.csproj -c Release -o "$Run/client" -v:q
if($LASTEXITCODE){throw 'diagnostic client failed'}
$env:VOSTOK_STAGED_CLIENT_DLL="$Run/client/VostokModClient.dll"
Copy-Item $env:VOSTOK_STAGED_CLIENT_DLL "$iso/Windows/Client/" -Force
Copy-Item Windows/Server/VostokModServer.dll "$iso/Windows/Server/" -Force
Copy-Item Shaders/*.mgfxo "$iso/Shaders/" -Force
dotnet build tools/SnowVerify -c Release "-p:VostokClientDll=$env:VOSTOK_STAGED_CLIENT_DLL" -v:q
if($LASTEXITCODE){throw 'verifier failed'}
