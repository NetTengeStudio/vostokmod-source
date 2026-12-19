[CmdletBinding()]
param(
    [ValidateSet('Xml', 'Client', 'Server', 'Both', 'Arch', 'Package')]
    [string]$Check = 'Xml',

    [string]$OutputDirectory,
    [string]$RunDirectory,
    [string]$ModRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$ManifestRoot,
    [string]$BuildProject
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$ModRoot = (Resolve-Path -LiteralPath $ModRoot).Path
. (Join-Path $PSScriptRoot 'Build/ReleaseBundle.ps1')

if ($Check -in 'Xml', 'Package') {
    $packageRoot = if ($ManifestRoot) { (Resolve-Path -LiteralPath $ManifestRoot).Path } else { $ModRoot }
    $assemblies = @()
    $referenceCount = 0
    foreach ($manifest in 'filelist.xml', 'PluginInfo.xml') {
        $manifestPath = Join-Path $packageRoot $manifest
        [xml]$document = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8
        if ($manifest -eq 'filelist.xml') {
            $pluginEntries = @($document.SelectNodes('/contentpackage/PluginInfo/@file'))
            if ($pluginEntries.Count -ne 1 -or $pluginEntries[0].Value.Replace('\', '/') -cne '%ModDir%/PluginInfo.xml') {
                throw 'Expected one native PluginInfo.xml reference in filelist.xml.'
            }
        }
        foreach ($attribute in $document.SelectNodes('//@file | //@assemblypath')) {
            if ($attribute.Value -match '^%ModDir%[/\\](.+)$') {
                $relative = $Matches[1].Replace('\', '/')
                if ($relative -match '(^|/)\.\.(/|$)|^/|:') { throw "Invalid local manifest path: $($attribute.Value)" }
                if ($attribute.Name -eq 'assemblypath') {
                    $referencePath = Join-Path $packageRoot $relative
                    $assemblies += $relative
                    $expected = switch ($attribute.OwnerElement.targets) {
                        'Client' { 'Windows/Client/VostokModClient.dll' }
                        'Server' { 'Windows/Server/VostokModServer.dll' }
                        default { throw "Unexpected platform target '$($attribute.OwnerElement.targets)'." }
                    }
                    if ($attribute.OwnerElement.platforms -cne 'Windows' -or $relative -cne $expected) {
                        throw "Unexpected assembly manifest mapping: $expected"
                    }
                } else {
                    $referencePath = Join-Path $ModRoot $relative
                }
                if (!(Test-Path -LiteralPath $referencePath -PathType Leaf)) {
                    throw "$manifest references missing file: $($attribute.Value)"
                }
                $referenceCount++
            }
        }
    }
    Assert-VostokExactPaths @('Windows/Client/VostokModClient.dll', 'Windows/Server/VostokModServer.dll') $assemblies 'PluginInfo assembly'
    Write-Output "XML structure passed: 2 manifests, $referenceCount local file references (not a binary freshness check)."
    if ($Check -eq 'Package') {
        $gameVersion = [version]'1.15.40.0'
        $filelist = [xml](Get-Content -LiteralPath (Join-Path $packageRoot 'filelist.xml') -Raw)
        if ([version]$filelist.contentpackage.gameversion -ne $gameVersion) { throw "Expected game $gameVersion." }
        foreach ($side in 'Client', 'Server') {
            $dll = Join-Path $packageRoot "Windows/$side/VostokMod$side.dll"
            $pdb = [IO.Path]::ChangeExtension($dll, '.pdb')
            Assert-VostokDllPdbPair $dll $pdb $side $gameVersion
            Assert-VostokPdbSource $pdb $side $ModRoot
        }
        Write-Output 'PACKAGE: both Windows DLL/PDB pairs match the source checkout. Game not run.'
    }
    return
}

if ($Check -eq 'Arch') {
    $archProj = Join-Path $ModRoot 'tests/Vostok.ArchTests/Vostok.ArchTests.csproj'
    foreach ($side in 'Server', 'Client') {
        & dotnet run --project $archProj -c Release "-p:BuildTarget=$side" -p:GameVersion=1.15.40.0
        if ($LASTEXITCODE -ne 0) { throw "Vostok.ArchTests failed for $side (exit=$LASTEXITCODE)" }
    }
    return
}

if ([bool]$OutputDirectory -eq [bool]$RunDirectory) {
    throw 'Pass exactly one of -OutputDirectory (creates a unique run) or -RunDirectory (caller owns exact path).'
}
$source = Join-Path $ModRoot 'Source'
if ($BuildProject) {
    $BuildProject = (Resolve-Path -LiteralPath $BuildProject).Path
    $buildRoot = Split-Path -Parent $BuildProject
    if (!(Test-Path -LiteralPath (Join-Path $buildRoot 'obj/project.assets.json') -PathType Leaf)) {
        throw "Restore the helper project's dependencies before building: $BuildProject"
    }
}

if (!$BuildProject) { Assert-VostokWindowsBuildInputs $env:GamePath }

if ($OutputDirectory) {
    Assert-VostokOutsideGame ([IO.Path]::GetFullPath($OutputDirectory)) $env:GamePath
    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    $RunDirectory = Join-Path $OutputDirectory ('vostok-' + [guid]::NewGuid().ToString('N'))
}
Assert-VostokOutsideGame ([IO.Path]::GetFullPath($RunDirectory)) $env:GamePath
# Never select another run by mtime and never reuse a caller's old build path.
$runPath = (New-Item -ItemType Directory -Path $RunDirectory -ErrorAction Stop).FullName
$tempPath = (New-Item -ItemType Directory -Path (Join-Path $runPath 'temp')).FullName
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
$env:TEMP = $tempPath
$env:TMP = $tempPath

$targets = if ($Check -eq 'Both') { 'Client', 'Server' } else { $Check }
$failed = $false
try {
    foreach ($target in $targets) {
        $targetPath = Join-Path $runPath $target
        $log = Join-Path $runPath "$target.log"
        if ($BuildProject) {
            $project = $BuildProject
            $buildOptions = @('--no-restore', '-p:GenerateAssemblyInfo=false',
                "-p:Flavor=$target", "-p:IntermediateOutputPath=$targetPath/obj/")
        } else {
            $project = Join-Path $PSScriptRoot "Build/$target/VostokMod$target.csproj"
            $buildOptions = @('--artifacts-path', (Join-Path $runPath 'msbuild'))
        }
        & dotnet build $project -c Release -v:minimal --nologo @buildOptions `
            -warnaserror -p:UseSharedCompilation=false "-p:ModSources=$source" -o "$targetPath/bin" *> $log
        $buildExit = $LASTEXITCODE
        Write-Output "$target build exit=$buildExit. Log: $log"
        if ($buildExit -ne 0) {
            $failed = $true
            $errors = Get-Content -LiteralPath $log | Where-Object { $_ -match '\berror\b' } | Select-Object -First 8
            if ($errors) { $errors } else { Get-Content -LiteralPath $log -Tail 8 }
        } else {
            $assembly = Join-Path $targetPath "bin/VostokMod$target.dll"
            if (!(Test-Path -LiteralPath $assembly -PathType Leaf)) {
                $failed = $true
                Write-Output "Expected assembly is missing: $assembly"
            } elseif (!$BuildProject) {
                try {
                    $pdb = [IO.Path]::ChangeExtension($assembly, '.pdb')
                    Assert-VostokDllPdbPair $assembly $pdb $target ([version]'1.15.40.0')
                    Assert-VostokPdbSource $pdb $target $ModRoot
                } catch {
                    $failed = $true
                    Write-Output "Production output rejected: $($_.Exception.Message)"
                }
            }
            Get-Content -LiteralPath $log -Tail 5
        }
    }
} finally {
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
}
if ($failed) { exit 1 }
