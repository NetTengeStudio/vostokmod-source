[CmdletBinding()]
param(
    [ValidateSet('Xml', 'Client', 'Server', 'Both', 'Arch')]
    [string]$Check = 'Xml',

    [string]$OutputDirectory,
    [string]$ModRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$BuildProject
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$ModRoot = (Resolve-Path -LiteralPath $ModRoot).Path

if ($Check -eq 'Xml') {
    $referenceCount = 0
    foreach ($manifest in 'filelist.xml', 'PluginInfo.xml') {
        $manifestPath = Join-Path $ModRoot $manifest
        [xml]$document = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8
        foreach ($attribute in $document.SelectNodes('//@file | //@assemblypath')) {
            if ($attribute.Value -match '^%ModDir%[/\\](.+)$') {
                $referencePath = Join-Path $ModRoot $Matches[1]
                if (!(Test-Path -LiteralPath $referencePath -PathType Leaf)) {
                    throw "$manifest references missing file: $($attribute.Value)"
                }
                $referenceCount++
            }
        }
    }
    Write-Output "XML passed: 2 manifests, $referenceCount local file references."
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

if (!$OutputDirectory) {
    throw 'Pass -OutputDirectory in a writable workspace to keep logs and binaries.'
}
$source = Join-Path $ModRoot 'Source'
if ($BuildProject) {
    $BuildProject = (Resolve-Path -LiteralPath $BuildProject).Path
    $buildRoot = Split-Path -Parent $BuildProject
    if (!(Test-Path -LiteralPath (Join-Path $buildRoot 'obj/project.assets.json') -PathType Leaf)) {
        throw "Restore the helper project's dependencies before building: $BuildProject"
    }
}

# Each run keeps its own logs and intermediate files.
$runName = 'vostok-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff') + "-$PID"
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$runPath = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory $runName)).FullName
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
            -p:UseSharedCompilation=false "-p:ModSources=$source" -o "$targetPath/bin" *> $log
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
            }
            Get-Content -LiteralPath $log -Tail 5
        }
    }
} finally {
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
}
if ($failed) { exit 1 }
