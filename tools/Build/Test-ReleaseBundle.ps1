#requires -Version 7.2
<#
.SYNOPSIS
Offline checks against the checkout's tracked artifact bytes. No compiler, deployment, or game.
#>
[CmdletBinding()]
param([string]$Root = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)))
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseBundle.ps1')
$Root = [IO.Path]::GetFullPath($Root)
$temp = Join-Path ([IO.Path]::GetTempPath()) ('vostok-bundle-test-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($temp)

function Expect-Rejected([scriptblock]$Run, [string]$Pattern) {
    $reason = $null
    try { & $Run } catch { $reason = $_.Exception.Message }
    if ($reason -notmatch $Pattern) { throw "Expected rejection matching '$Pattern'; received '$reason'." }
    Write-Host "[PASS] rejection: $reason"
}

try {
    $gameVersion = [version](([xml](Get-Content -LiteralPath (Join-Path $Root 'filelist.xml') -Raw)).contentpackage.gameversion)
    $client = Join-Path $Root 'Windows/Client/VostokModClient.dll'
    $clientPdb = [IO.Path]::ChangeExtension($client, '.pdb')
    $server = Join-Path $Root 'Windows/Server/VostokModServer.dll'
    $serverPdb = [IO.Path]::ChangeExtension($server, '.pdb')
    Assert-VostokDllPdbPair $client $clientPdb Client $gameVersion
    Assert-VostokDllPdbPair $server $serverPdb Server $gameVersion
    Expect-Rejected { Assert-VostokDllPdbPair $client $clientPdb Server $gameVersion } 'Incorrect assembly identity'
    Expect-Rejected { Assert-VostokDllPdbPair $client $serverPdb Client $gameVersion } 'GUID/Stamp'

    # Keep header, Guid, and assembly metadata fixed, perturb one CodeView identity field at a time.
    $stream = [IO.File]::OpenRead($client)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $entries = $pe.ReadDebugDirectory()
            $index = 0
            while ($entries[$index].Type -ne [Reflection.PortableExecutable.DebugDirectoryEntryType]::CodeView) { $index++ }
            $stampOffset = $pe.PEHeaders.GetContainingSectionIndex($pe.PEHeaders.PEHeader.DebugTableDirectory.RelativeVirtualAddress)
            $section = $pe.PEHeaders.SectionHeaders[$stampOffset]
            $stampOffset = $pe.PEHeaders.PEHeader.DebugTableDirectory.RelativeVirtualAddress - $section.VirtualAddress + $section.PointerToRawData + 28 * $index + 4
            $ageOffset = $entries[$index].DataPointer + 20
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
    $bad = Join-Path $temp 'VostokModClient.dll'
    $bytes = [IO.File]::ReadAllBytes($client)
    $bytes[$ageOffset] = $bytes[$ageOffset] -bxor 8
    [IO.File]::WriteAllBytes($bad, $bytes)
    Expect-Rejected { Assert-VostokDllPdbPair $bad $clientPdb Client $gameVersion } 'Age=1'
    $bytes[$ageOffset] = $bytes[$ageOffset] -bxor 8
    $bytes[$stampOffset] = $bytes[$stampOffset] -bxor 8
    [IO.File]::WriteAllBytes($bad, $bytes)
    Expect-Rejected { Assert-VostokDllPdbPair $bad $clientPdb Client $gameVersion } 'GUID/Stamp'

    $inventory = Get-VostokShaderInventory $Root
    Assert-VostokShaderInputs $Root $inventory $true
    Assert-VostokShaderOutputs $Root $inventory $true
    $shaderRoot = Join-Path $temp 'shaders'
    foreach ($directory in 'Shaders', 'Content') {
        [void][IO.Directory]::CreateDirectory((Join-Path $shaderRoot $directory))
    }
    [void][IO.Directory]::CreateDirectory((Join-Path $shaderRoot 'Content/Vehicles/Shaders'))
    foreach ($file in @(Get-VostokShaderInputPaths $inventory) + @(Get-VostokShaderProfiles $inventory | ForEach-Object Path)) {
        $dst = Join-Path $shaderRoot $file
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $dst))
        Copy-Item -LiteralPath (Join-Path $Root $file) -Destination $dst
    }
    $extra = Join-Path $shaderRoot 'Shaders/Unexpected.fx'
    Set-Content -LiteralPath $extra 'not in inventory'
    Expect-Rejected { Get-VostokShaderInventory $shaderRoot } 'extra=.*Unexpected.fx'
    [IO.File]::Delete($extra)
    $pair = @(Get-VostokShaderProfiles $inventory)[0]
    $oneBinary = Join-Path $shaderRoot $pair.Path
    [IO.File]::Delete($oneBinary)
    Expect-Rejected { Assert-VostokShaderOutputs $shaderRoot $inventory $true } 'missing=.*mgfxo'
    [IO.File]::Copy((Join-Path $Root $pair.Path), $oneBinary)
    $bytes = [IO.File]::ReadAllBytes($oneBinary)
    $bytes[-1] = $bytes[-1] -bxor 1
    [IO.File]::WriteAllBytes($oneBinary, $bytes)
    Expect-Rejected { Assert-VostokShaderOutputs $shaderRoot $inventory $true } 'unrecognized bytes'
    Add-Content -LiteralPath (Join-Path $shaderRoot $inventory.units[0].source) '// changed'
    Expect-Rejected { Assert-VostokShaderInputs $shaderRoot $inventory $true } 'changed input'
    $oneSource = Join-Path $shaderRoot $inventory.units[0].source
    Add-Content -LiteralPath $oneSource '#include "Forgotten.fxh"'
    Expect-Rejected { Assert-VostokShaderInputs $shaderRoot $inventory $false } 'Missing shader input .*Forgotten.fxh'
    Set-Content -LiteralPath (Join-Path (Split-Path -Parent $oneSource) 'Forgotten.fxh') '// unexpected input'
    Expect-Rejected { Assert-VostokShaderInputs $shaderRoot $inventory $false } 'extra=.*Forgotten.fxh'

    $stage = Join-Path $temp '.pending'
    $published = Join-Path $temp 'bundle'
    [void][IO.Directory]::CreateDirectory($stage)
    [void][IO.Directory]::CreateDirectory($published)
    Set-Content -LiteralPath (Join-Path $published 'sentinel') 'original'
    Set-Content -LiteralPath (Join-Path $stage 'marker') 'replacement'
    Expect-Rejected { Publish-VostokBundle $stage $published } '.'
    if ((Get-Content -LiteralPath (Join-Path $published 'sentinel')) -cne 'original' -or
        (Test-Path -LiteralPath (Join-Path $published 'marker')) -or !(Test-Path -LiteralPath (Join-Path $stage 'marker'))) {
        throw 'Rejected publication modified the existing bundle.'
    }
    $fresh = Join-Path $temp 'fresh'
    Publish-VostokBundle $stage $fresh
    if ((Test-Path -LiteralPath $stage) -or !(Test-Path -LiteralPath (Join-Path $fresh 'marker'))) {
        throw 'New bundle was not published as a whole.'
    }
    Expect-Rejected { Assert-VostokOutsideGame (Join-Path $published 'sub') $published } 'must not be inside'
    Write-Output 'PASS: offline release bundle verification; no native build or game acceptance.'
} finally {
    [IO.Directory]::Delete($temp, $true)
}
