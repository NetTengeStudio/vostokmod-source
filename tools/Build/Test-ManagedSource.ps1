#requires -Version 7.2
# Compile a tiny portable-PDB fixture with the shipping project's document layout.
# Does not require the game or publish anything.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseBundle.ps1')
$root = Join-Path ([IO.Path]::GetTempPath()) "vostok-source-$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path "$root/Source/Shared","$root/Source/Client","$root/tools/Build"

function Reject([scriptblock]$Run, [string]$Expected) {
    $why = $null
    try { & $Run } catch { $why = $_.Exception.Message }
    if ($why -notmatch $Expected) { throw "Expected '$Expected', got '$why'." }
    Write-Output "[REJECTED] $why"
}
try {
    Set-Content -LiteralPath "$root/Fixture.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework><DebugType>portable</DebugType>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems><GenerateAssemblyInfo>false</GenerateAssemblyInfo>
  </PropertyGroup>
  <ItemGroup><Compile Include="Source/**/*.cs;tools/Build/AccessChecks.cs" /></ItemGroup>
</Project>
'@
    Set-Content -LiteralPath "$root/NuGet.Config" '<configuration><packageSources><clear /></packageSources></configuration>'
    $shared = "$root/Source/Shared/One.cs"
    Set-Content -LiteralPath $shared 'class One {}'
    Set-Content -LiteralPath "$root/Source/Client/Two.cs" 'class Two {}'
    Set-Content -LiteralPath "$root/tools/Build/AccessChecks.cs" 'class Access {}'
    & dotnet build "$root/Fixture.csproj" -c Release --nologo -warnaserror -p:UseSharedCompilation=false
    if ($LASTEXITCODE) { throw "PDB fixture build exit=$LASTEXITCODE." }
    $pdb = "$root/bin/Release/net8.0/Fixture.pdb"
    $check = { Assert-VostokPdbSource $pdb Client $root }
    & $check
    $add = "$root/Source/Client/Added.cs"
    Set-Content -LiteralPath $add 'class Added {}'
    Reject $check 'lacks 1 source inputs'
    [IO.File]::Delete($add)
    Set-Content -LiteralPath $shared 'class New {}'
    Reject $check 'source bytes differ'
    [IO.File]::Delete($shared)
    Reject $check 'unexpected, removed or duplicate input'
    Reject { Assert-VostokWindowsBuildInputs $root } 'Required installed game file is missing'
    Write-Output 'PASS: fresh PDB; changed, added and removed managed inputs rejected; missing game rejected. No game run.'
} finally { [IO.Directory]::Delete($root, $true) }
