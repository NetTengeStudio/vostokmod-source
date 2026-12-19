# Shared production verification / publication. Dot-source from build entry points.
function Assert-VostokExactPaths([string[]]$Expected, [string[]]$Actual, [string]$Label) {
    $missing = @($Expected | Where-Object { $_ -cnotin $Actual })
    $extra = @($Actual | Where-Object { $_ -cnotin $Expected })
    if ($missing.Count -or $extra.Count -or $Expected.Count -ne $Actual.Count) {
        throw "$Label inventory mismatch: missing=[$($missing -join ', ')] extra=[$($extra -join ', ')]"
    }
}

function Get-VostokTextHash([string]$Path) {
    $bytes = [IO.File]::ReadAllBytes($Path)
    # Normalize only CRLF; do not strip comments, BOM, or other source inputs.
    $encoding = [Text.Encoding]::Latin1
    $normalized = $encoding.GetBytes($encoding.GetString($bytes).Replace("`r`n", "`n"))
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($normalized))
}

function Get-VostokShaderInventory([string]$Root) {
    $inventory = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'ShaderInventory.json') -Raw | ConvertFrom-Json -AsHashtable
    if ($inventory.schema -ne 1 -or !$inventory.baseline -or !$inventory.units.Count) { throw 'Invalid build shader inventory.' }
    $dirs = 'Shaders', 'Content/Vehicles/Shaders'
    $sourcePaths = @($inventory.units | ForEach-Object { $_.source })
    $actual = @($dirs | ForEach-Object {
        Get-ChildItem -LiteralPath (Join-Path $Root $_) -Recurse -File -Filter '*.fx' | ForEach-Object {
            [IO.Path]::GetRelativePath($Root, $_.FullName).Replace('\', '/')
        }
    })
    Assert-VostokExactPaths $sourcePaths $actual 'FX source'
    $inventory
}

function Get-VostokShaderIncludes([string]$Root, [string]$Source) {
    $pending = [Collections.Generic.Queue[string]]::new()
    $known = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $pending.Enqueue($Source)
    while ($pending.Count) {
        $path = $pending.Dequeue()
        $absolute = Join-Path $Root $path
        if (!(Test-Path -LiteralPath $absolute -PathType Leaf)) { throw "Missing shader input $path." }
        foreach ($line in [IO.File]::ReadAllLines($absolute)) {
            if ($line -notmatch '^\s*#\s*include\b') { continue }
            if ($line -notmatch '^\s*#\s*include\s+"([^"]+)"\s*(?://.*)?$') {
                throw "Unsupported shader include directive in ${path}: $line"
            }
            $resolved = [IO.Path]::GetFullPath([IO.Path]::Combine((Split-Path -Parent $absolute), $Matches[1]))
            $relative = [IO.Path]::GetRelativePath($Root, $resolved).Replace('\', '/')
            if ($relative -eq '..' -or $relative.StartsWith('../') -or [IO.Path]::IsPathRooted($relative)) {
                throw "Shader include escapes source root: $path -> $relative"
            }
            if ($known.Add($relative)) { $pending.Enqueue($relative) }
        }
    }
    $known | Sort-Object -CaseSensitive
}

function Get-VostokShaderProfiles($Inventory) {
    foreach ($unit in $Inventory.units) {
        if (@($unit.profiles.Keys).Count -ne 2 -or 'dx11' -cnotin $unit.profiles.Keys -or 'opengl' -cnotin $unit.profiles.Keys) {
            throw "Invalid profile map: $($unit.source)"
        }
        foreach ($profile in 'dx11', 'opengl') {
            [pscustomobject]@{
                Unit = $unit
                Path = ($unit.source -replace '\.fx$', "_$profile.mgfxo")
                Profile = $(if ($profile -eq 'dx11') { 'DirectX_11' } else { 'OpenGL' })
                ProfileByte = [byte]($profile -eq 'dx11')
                ExpectedSha = $unit.profiles[$profile]
            }
        }
    }
}

function Assert-VostokShaderInputs([string]$Root, $Inventory, [bool]$RequireRecorded) {
    foreach ($unit in $Inventory.units) {
        $includePaths = @($unit.includes | ForEach-Object { $_.path })
        Assert-VostokExactPaths $includePaths @(Get-VostokShaderIncludes $Root $unit.source) "$($unit.source) includes"
        if ($RequireRecorded) {
            $inputs = @(@{ path = $unit.source; sha256 = $unit.sourceSha256 }) + @($unit.includes)
            if ($unit.Contains('define')) {
                $inputs += @{ path = $unit.define.file; sha256 = $unit.define.sha256 }
            }
            foreach ($inputFile in $inputs) {
                if ((Get-VostokTextHash (Join-Path $Root $inputFile.path)) -ne $inputFile.sha256) {
                    throw "No recorded shader fallback for changed input '$($inputFile.path)'; build with -Shaders."
                }
            }
        }
    }
}

function Get-VostokShaderInputPaths($Inventory) {
    $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($unit in $Inventory.units) {
        [void]$paths.Add($unit.source)
        foreach ($include in $unit.includes) { [void]$paths.Add($include.path) }
        if ($unit.Contains('define')) { [void]$paths.Add($unit.define.file) }
    }
    $paths | Sort-Object -CaseSensitive
}

function Assert-VostokShaderOutputs([string]$Root, $Inventory, [bool]$RequireRecorded) {
    $profiles = @(Get-VostokShaderProfiles $Inventory)
    $actual = @('Shaders', 'Content/Vehicles/Shaders' | ForEach-Object {
        Get-ChildItem -LiteralPath (Join-Path $Root $_) -Recurse -File -Filter '*.mgfxo' | ForEach-Object {
            [IO.Path]::GetRelativePath($Root, $_.FullName).Replace('\', '/')
        }
    })
    Assert-VostokExactPaths @($profiles.Path) $actual 'MGFX output'
    foreach ($pair in $profiles) {
        $path = Join-Path $Root $pair.Path
        $b = [IO.File]::ReadAllBytes($path)
        if ($b.Length -lt 32 -or [Text.Encoding]::ASCII.GetString($b, 0, 4) -cne 'MGFX' -or $b[4] -ne 8 -or $b[5] -ne $pair.ProfileByte) {
            throw "Invalid MGFX v8 profile: $($pair.Path)"
        }
        if ($RequireRecorded -and (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $pair.ExpectedSha) {
            throw "No recorded shader fallback for unrecognized bytes '$($pair.Path)'; build with -Shaders."
        }
    }
}

function Assert-VostokDllPdbPair([string]$DllPath, [string]$PdbPath, [string]$Side, [version]$GameVersion) {
    $dfs = [IO.File]::OpenRead($DllPath)
    try {
        $pfs = [IO.File]::OpenRead($PdbPath)
        try {
            $pe = [Reflection.PortableExecutable.PEReader]::new($dfs)
            try {
                $pdb = [Reflection.Metadata.MetadataReaderProvider]::FromPortablePdbStream($pfs)
                try {
                    $entries = @($pe.ReadDebugDirectory() | Where-Object { $_.Type -eq [Reflection.PortableExecutable.DebugDirectoryEntryType]::CodeView })
                    if ($entries.Count -ne 1) { throw "Expected one CodeView entry: $DllPath" }
                    $entry = $entries[0]
                    $cv = $pe.ReadCodeViewDebugDirectoryData($entry)
                    $id = $pdb.GetMetadataReader().DebugMetadataHeader.Id
                    if ($id.Length -ne 20 -or $entry.MinorVersion -ne 0x504d -or $cv.Age -ne 1) {
                        throw "Expected portable CodeView (Age=1) and PDB id for $Side."
                    }
                    $guid = [Guid]::new([byte[]]$id[0..15])
                    $stamp = [BitConverter]::ToUInt32([byte[]]$id[16..19], 0)
                    if ($cv.Guid -ne $guid -or $entry.Stamp -ne $stamp) {
                        throw "DLL/PDB content ID (GUID/Stamp) mismatch for $Side."
                    }
                    $md = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
                    $main = $md.GetAssemblyDefinition()
                    if ($md.GetString($main.Name) -cne "VostokMod$Side") { throw "Incorrect assembly identity for $Side." }
                    $expected = if ($Side -eq 'Server') { 'DedicatedServer' } else { 'Barotrauma' }
                    $forbidden = if ($Side -eq 'Server') {
                        'Barotrauma', 'MonoGame.Framework', 'MonoGame.Framework.Windows.NetStandard', 'SharpDX', 'SharpDX.Direct3D11', 'SharpDX.DXGI'
                    } else { 'DedicatedServer' }
                    $found = $false
                    foreach ($handle in $md.AssemblyReferences) {
                        $reference = $md.GetAssemblyReference($handle)
                        $name = $md.GetString($reference.Name)
                        if ($name -in $forbidden) { throw "$Side references forbidden assembly '$name'." }
                        if ($name -ceq $expected) {
                            if ($reference.Version -ne $GameVersion) { throw "$Side engine version $($reference.Version); expected $GameVersion." }
                            $found = $true
                        }
                    }
                    if (!$found) { throw "$Side lacks engine reference '$expected'." }
                    Write-Host "[PAIR-OK] $Side GUID=$guid Stamp=$stamp Age=$($cv.Age)"
                } finally { $pdb.Dispose() }
            } finally { $pe.Dispose() }
        } finally { $pfs.Dispose() }
    } finally { $dfs.Dispose() }
}

function Assert-VostokWindowsBuildInputs([string]$GamePath) {
    if (!$GamePath) { throw 'Set GamePath to the Windows Barotrauma 1.15.40.0 installation. NuGet references are compile-only.' }
    foreach ($file in 'Barotrauma.exe', 'DedicatedServer.exe', 'Barotrauma.dll', 'DedicatedServer.dll', 'Mono.Cecil.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $GamePath $file) -PathType Leaf)) { throw "Required installed game file is missing: $file." }
    }
    foreach ($name in 'Barotrauma', 'DedicatedServer') {
        $id = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $GamePath "$name.dll"))
        if ($id.Name -cne $name -or $id.Version -ne [version]'1.15.40.0') { throw "Expected $name 1.15.40.0 in GamePath; found $id." }
    }
}

# Pair identity alone also passes old, internally consistent DLL/PDB pairs. The portable
# PDB from the shipping project records *every* input document, including AccessChecks.cs.
# Resolve only files discovered from the checkout, never an absolute build-machine path in a PDB.
function Assert-VostokPdbSource([string]$PdbPath, [string]$Side, [string]$Root) {
    $expected = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    foreach ($directory in @("Source/Shared", "Source/$Side")) {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $Root $directory) -Filter '*.cs' -File -Recurse) {
            $name = [IO.Path]::GetRelativePath($Root, $file.FullName).Replace('\', '/')
            $expected.Add($name, $file.FullName)
        }
    }
    $expected.Add('tools/Build/AccessChecks.cs', (Join-Path $Root 'tools/Build/AccessChecks.cs'))
    $count = $expected.Count
    $fs = [IO.File]::OpenRead($PdbPath)
    try {
        $pdb = [Reflection.Metadata.MetadataReaderProvider]::FromPortablePdbStream($fs)
        try {
            $reader = $pdb.GetMetadataReader()
            foreach ($handle in $reader.Documents) {
                $doc = $reader.GetDocument($handle)
                $name = $reader.GetString($doc.Name).Replace('\', '/')
                # The SDK generates this one TFM attribute outside Source/ in a temporary obj path.
                if ($name -cmatch '(?:^|/)\.NETCoreApp,Version=v8\.0\.AssemblyAttributes\.cs$') { continue }
                if ($name -cnotmatch '(?:^|/)(Source/(?:Client|Server|Shared)/.+\.cs|tools/Build/AccessChecks\.cs)$' -or
                    !$expected.ContainsKey($Matches[1])) {
                    throw "$Side PDB: unexpected, removed or duplicate input '$name'; rebuild the Windows pair."
                }
                $rel = $Matches[1]
                if ($reader.GetGuid($doc.HashAlgorithm) -ne [guid]'8829d00f-11b8-4213-878b-770e8597ac16') {
                    throw "$Side PDB: expected SHA256 document checksum for '$rel'."
                }
                $recorded = [Convert]::ToHexString($reader.GetBlobBytes($doc.Hash))
                if ((Get-FileHash -LiteralPath $expected[$rel] -Algorithm SHA256).Hash -cne $recorded) {
                    throw "$Side PDB: source bytes differ for '$rel'; SOURCE-ONLY until rebuilt from this checkout."
                }
                [void]$expected.Remove($rel)
            }
        } finally { $pdb.Dispose() }
    } finally { $fs.Dispose() }
    if ($expected.Count) {
        throw "$Side PDB lacks $($expected.Count) source inputs, including '$(@($expected.Keys)[0])'; rebuild."
    }
    Write-Output "[SOURCE-OK] $Side $count managed source checksums."
}

# The published object is one immutable overlay, not a series of edits to repo files or LocalMods.
# Only a new sibling path is allowed; rename is the one visibility point. Failure leaves an old bundle untouched.
function Publish-VostokBundle([string]$Stage, [string]$Destination) {
    $Stage = [IO.Path]::GetFullPath($Stage)
    $Destination = [IO.Path]::GetFullPath($Destination)
    if ((Split-Path -Parent $Stage) -cne (Split-Path -Parent $Destination)) {
        throw 'Bundle stage and destination must be siblings.'
    }
    [IO.Directory]::Move($Stage, $Destination)
}

function Assert-VostokOutsideGame([string]$OutputPath, [string]$GamePath) {
    if (!$GamePath) { return }
    $game = [IO.Path]::GetFullPath($GamePath)
    $relative = [IO.Path]::GetRelativePath($game, $OutputPath)
    if ($relative -eq '.' -or ($relative -ne '..' -and !$relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar) -and ![IO.Path]::IsPathRooted($relative))) {
        throw 'Artifact output must not be inside the Barotrauma installation.'
    }
}
