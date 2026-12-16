param(
  [Parameter(Mandatory)][string]$Walk,
  [Parameter(Mandatory)][string]$Truck,
  [string]$MP
)
$ErrorActionPreference='Stop'
$verifier=Join-Path $PSScriptRoot '../SnowVerify/bin/Release/net8.0/VostokSnowVerify.dll'
$stems=@('01_mi8_walk_macro','02_boots_closeup_macro','03_shallow_crust_shovel_macro','05_low_preset_macro') |
  ForEach-Object {Join-Path $Walk $_}
$stems+=@('start','forward','macro','tread','tread2','fast','reverse') |
  ForEach-Object {Join-Path $Truck "$_/truck_$_"}
$stems+=Join-Path $Truck 'truck_blast'
if($MP){$stems+=Join-Path $MP '06_map_topology_overview/mp_late_join/late_join_client2'}
foreach($stem in $stems) {
  foreach($suffix in '_raw.png','_section.json','_pass1.png'){
    if(!(Test-Path -LiteralPath "$stem$suffix" -PathType Leaf)){throw "Missing $stem$suffix"}
  }
}
dotnet $verifier --sections @stems
if($LASTEXITCODE -ne 0){throw "Live section audit failed ($LASTEXITCODE)"}
