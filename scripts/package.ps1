#Requires -Version 7.2
# Called by build.ps1 after both publishes. Compression and verification are sequential.
using namespace System.IO
using namespace System.IO.Compression
using namespace System.Security.Cryptography
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $Staging, [switch] $Offline, [string] $ComponentCache)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$env:DOTNET_PROCESSOR_COUNT = '1'

$root = [Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$stagingPath = (Resolve-Path -LiteralPath $Staging).Path
$publishRoot = [Path]::GetFullPath((Join-Path $root 'artifacts/publish'))
if ([Path]::GetDirectoryName($stagingPath) -ne $publishRoot -or
    [Path]::GetFileName($stagingPath) -notmatch '^[a-fA-F0-9]{32}$') {
    throw 'Unexpected staging directory.'
}

$dist = [Directory]::CreateDirectory((Join-Path $root 'dist')).FullName
$props = [xml][File]::ReadAllText((Join-Path $root 'Directory.Build.props'))
$version = $props.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-component version.' }
$hashes = [Collections.Generic.List[string]]::new()
$executables = [Collections.Generic.List[string]]::new()

function Get-LumaHash([string] $File) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $File).Hash.ToLowerInvariant()
}

function New-LumaArchive([string] $Suffix, [Collections.IDictionary] $Map) {
    $title = "Luma-RGB-$version-$Suffix"
    $temp = Join-Path $stagingPath "$title.zip.tmp"
    $output = Join-Path $dist "$title.zip"
    $archive = [ZipFile]::Open($temp, [ZipArchiveMode]::Create, [Text.Encoding]::UTF8)
    $expected = @{}
    try {
        foreach ($name in ($Map.Keys | Sort-Object -CaseSensitive)) {
            if ($name -match '(^/|\\|:|(^|/)\.\.(/|$))') { throw "Invalid entry $name" }
            $source = Get-Item -LiteralPath $Map[$name] -Force
            if ($source.Attributes -band [FileAttributes]::ReparsePoint) { throw "Refusing link $source" }
            $entryName = "$title/$name"
            $expected[$entryName] = Get-LumaHash $source.FullName
            $entry = $archive.CreateEntry($entryName, [CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $from = $source.OpenRead()
            try {
                $to = $entry.Open()
                try { $from.CopyTo($to) } finally { $to.Dispose() }
            } finally { $from.Dispose() }
        }
    } finally { $archive.Dispose() }

    $reader = [ZipFile]::OpenRead($temp)
    try {
        foreach ($entry in $reader.Entries) {
            $stream = $entry.Open()
            try { $hash = [Convert]::ToHexString([SHA256]::HashData($stream)) }
            finally { $stream.Dispose() }
            if ($expected[$entry.FullName] -ne $hash) { throw "Invalid archive member $($entry.FullName)" }
            $expected.Remove($entry.FullName)
        }
        if ($expected.Count -ne 0) { throw "Missing files from $title" }
    } finally { $reader.Dispose() }
    [File]::Move($temp, $output, $true)
    $hashes.Add("$(Get-LumaHash $output)  $title.zip")
    Write-Host "Verified $title.zip ($($Map.Count) files)"
}

function Get-LumaRuntimePack([string] $Package) {
    $assetsFile = Join-Path $root 'src/Luma.Windows/obj/project.assets.json'
    $assets = [File]::ReadAllText($assetsFile) | ConvertFrom-Json -AsHashtable
    $framework = $assets.project.frameworks.Values | Select-Object -First 1
    $dep = $framework.downloadDependencies | Where-Object { $_.name -eq $Package } | Select-Object -First 1
    if ($null -eq $dep) { throw "Cannot determine $Package version from NuGet restore." }
    $packVersion = $dep.version.TrimStart('[').Split(',')[0]
    foreach ($folder in $assets.packageFolders.Keys) {
        $pack = Join-Path $folder "$Package/$packVersion"
        if ([Directory]::Exists($pack)) { return $pack }
    }
    throw "No installed $Package $packVersion. Runtime notices are required."
}

$runtime = Get-LumaRuntimePack 'Microsoft.NETCore.App.Runtime.win-x64'
$desktop = Get-LumaRuntimePack 'Microsoft.WindowsDesktop.App.Runtime.win-x64'

if ($Offline) {
    if (-not $ComponentCache) { $ComponentCache = Join-Path $root '.tools/official' }
    $offlineFiles = & (Join-Path $PSScriptRoot 'components.ps1') -Cache $ComponentCache
}

foreach ($flavor in 'compact', 'portable') {
    $inputDirectory = Join-Path $stagingPath $flavor
    $destination = [Directory]::CreateDirectory((Join-Path $dist $flavor)).FullName
    $items = @{
        'LICENSE' = Join-Path $root 'LICENSE'
        'NOTICE.md' = Join-Path $root 'NOTICE.md'
        '快速开始.md' = Join-Path $root 'docs/快速开始.md'
        'HARDWARE.md' = Join-Path $root 'docs/HARDWARE.md'
        'SCREEN.md' = Join-Path $root 'docs/SCREEN.md'
        'examples/scene.schema.json' = Join-Path $root 'docs/scene.schema.json'
    }
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root 'examples') -File) {
        if ($file.Extension -in '.json', '.hex', '.txt') { $items["examples/$($file.Name)"] = $file.FullName }
    }
    if ($flavor -eq 'portable') {
        $items['licenses/dotnet-LICENSE.txt'] = Join-Path $runtime 'LICENSE.TXT'
        $items['licenses/dotnet-THIRD-PARTY-NOTICES.txt'] = Join-Path $runtime 'THIRD-PARTY-NOTICES.TXT'
        $items['licenses/windowsdesktop-LICENSE.txt'] = Join-Path $desktop 'LICENSE'
    }
    $binaries = @(Get-ChildItem -LiteralPath $inputDirectory -File)
    if (-not ($binaries.Name -contains 'Luma.exe')) { throw "Missing $flavor executable" }
    if ($flavor -eq 'compact' -and ($binaries.Count -ne 1 -or $binaries[0].Length -gt 2MB)) {
        throw 'Compact release is no longer a small single executable.'
    }
    if ($flavor -eq 'portable' -and $binaries.Name -notcontains 'wpfgfx_cor3.dll') {
        throw 'Native WPF components are missing from portable release.'
    }
    foreach ($binary in $binaries) {
        if ($binary.Name -ne 'Luma.exe' -and $binary.Extension -ne '.dll') { throw "Unexpected file $binary" }
        $items[$binary.Name] = $binary.FullName
    }
    foreach ($name in @($items.Keys)) {
        $target = Join-Path $destination $name
        [void][Directory]::CreateDirectory([Path]::GetDirectoryName($target))
        [File]::Copy($items[$name], $target, $true)
        $items[$name] = $target
    }
    New-LumaArchive "win-x64-$flavor" $items
    $executables.Add("$(Get-LumaHash $items['Luma.exe'])  $flavor/Luma.exe")

    # Optional private kit, using the same compact executable. Keep the unmodified
    # vendor files out of the normal releases, the source archive and all app resources.
    if ($Offline -and $flavor -eq 'compact') {
        $offlineItems = $items.Clone()
        foreach ($file in $offlineFiles.Keys) { $offlineItems[$file] = $offlineFiles[$file] }
        $dir = [Directory]::CreateDirectory((Join-Path $dist 'integrated')).FullName
        foreach ($name in @($offlineItems.Keys)) {
            $target = Join-Path $dir $name
            [void][Directory]::CreateDirectory([Path]::GetDirectoryName($target))
            [File]::Copy($offlineItems[$name], $target, $true)
            $offlineItems[$name] = $target
        }
        New-LumaArchive 'win-x64-integrated' $offlineItems
        $executables.Add("$(Get-LumaHash $offlineItems['Luma.exe'])  integrated/Luma.exe")
    }
}

# Whitelist source inputs, including when building outside a Git checkout.
$source = @{}
foreach ($name in '.editorconfig', '.gitignore', '.gitattributes', 'Directory.Build.props', 'Luma.slnx',
    'global.json', 'README.md', 'LICENSE', 'NOTICE.md', 'CONTRIBUTING.md') {
    $source[$name] = Join-Path $root $name
}
function Add-LumaSource([string] $Folder) {
    foreach ($item in Get-ChildItem -LiteralPath $Folder -Force) {
        if ($item.Attributes -band [FileAttributes]::ReparsePoint) { continue }
        if ($item.PSIsContainer) {
            if ($item.Name -notin 'obj','bin','.vs','.git','.tools','artifacts','dist') { Add-LumaSource $item.FullName }
            continue
        }
        if ($item.Extension -notin '.cs','.xaml','.csproj','.manifest','.ico','.md','.png','.json',
            '.hex','.txt','.ps1','.yml','.yaml') { continue }
        $key = [Path]::GetRelativePath($root, $item.FullName).Replace('\', '/')
        $source[$key] = $item.FullName
    }
}
foreach ($folder in 'src','tests','examples','docs','scripts','.github') { Add-LumaSource (Join-Path $root $folder) }
New-LumaArchive 'source' $source
[File]::WriteAllLines((Join-Path $dist 'SHA256SUMS.txt'), $hashes, [Text.UTF8Encoding]::new($false))
[File]::WriteAllLines((Join-Path $dist 'EXECUTABLES.sha256'), $executables, [Text.UTF8Encoding]::new($false))
Write-Host "SHA-256 manifest written to $dist"

# Remove only the known build outputs we just archived. Preserve any unexpected file.
foreach ($flavor in 'compact', 'portable') {
    $dir = Join-Path $stagingPath $flavor
    if ((Get-Item -LiteralPath $dir).Attributes -band [FileAttributes]::ReparsePoint) { throw 'Unexpected link.' }
    foreach ($file in Get-ChildItem -LiteralPath $dir -File) {
        if ($file.Name -eq 'Luma.exe' -or $file.Extension -eq '.dll') { Remove-Item -LiteralPath $file.FullName }
    }
    [Directory]::Delete($dir, $false)
}
[Directory]::Delete($stagingPath, $false)
