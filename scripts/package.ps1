#Requires -Version 7.2
# Called by build.ps1 after both publishes. Compression and verification are sequential.
using namespace System.IO
using namespace System.IO.Compression
using namespace System.Security.Cryptography
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $Staging, [switch] $Offline, [string] $ComponentCache,
    [switch] $ThirdPartySources, [switch] $LocalTest)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$env:DOTNET_PROCESSOR_COUNT = '1'
if ($ThirdPartySources -and -not $Offline) { throw '-ThirdPartySources requires -Offline.' }

$root = [Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$stagingPath = (Resolve-Path -LiteralPath $Staging).Path
$publishRoot = [Path]::GetFullPath((Join-Path $root 'artifacts/publish'))
if ([Path]::GetDirectoryName($stagingPath) -ne $publishRoot -or
    [Path]::GetFileName($stagingPath) -notmatch '^[a-fA-F0-9]{32}$') {
    throw 'Unexpected staging directory.'
}

# A private build must not replace files that the release script can pick up.
$folder = if ($LocalTest) { 'artifacts/local-test' } else { 'dist' }
$dist = [Directory]::CreateDirectory((Join-Path $root $folder)).FullName
$props = [xml][File]::ReadAllText((Join-Path $root 'Directory.Build.props'))
$version = $props.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-component version.' }
if ($LocalTest) { $version += '-local' }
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
        # Keep the release runner's order even on systems that sort Chinese
        # filenames before Latin ones. ZIP entry order changes the digest.
        foreach ($name in ($Map.Keys | Sort-Object -CaseSensitive -Culture 'en-US')) {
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

function New-LumaDistribution([string] $Variant, [Collections.IDictionary] $Items) {
    # Use only this build's inputs, even if a previous run left extra files in dist.
    $destination = [Directory]::CreateDirectory((Join-Path $dist $Variant)).FullName
    $copies = @{}
    foreach ($name in $Items.Keys) {
        $target = Join-Path $destination $name
        [void][Directory]::CreateDirectory([Path]::GetDirectoryName($target))
        [File]::Copy($Items[$name], $target, $true)
        $copies[$name] = $target
    }
    New-LumaArchive "win-x64-$Variant" $copies
    $executables.Add("$(Get-LumaHash $copies['Luma.exe'])  $Variant/Luma.exe")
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

$manifest = [File]::ReadAllText((Join-Path $root 'src/Luma.Windows/Hardware/Native.json')) | ConvertFrom-Json
$notices = @{}
foreach ($license in 'Hardware.txt', 'PawnIO-GPL-2.0.txt', 'PawnIO.Modules-LGPL-2.1.txt') {
    $notices["licenses/$license"] = Join-Path $root "docs/licenses/$license"
}
if ($Offline) {
    if (-not $ComponentCache) { $ComponentCache = Join-Path $root '.tools/official' }
    $offlineFiles = & (Join-Path $PSScriptRoot 'components.ps1') -Cache $ComponentCache
    $required = @('Components/manifest.json', "Components/$($manifest.Driver.Name)")
    if ($offlineFiles.Count -ne $required.Count) { throw 'Unexpected offline component.' }
    foreach ($name in $required) {
        if (-not $offlineFiles.ContainsKey($name)) { throw "Missing offline component: $name" }
    }
    if ($ThirdPartySources) {
        $upstream = & (Join-Path $PSScriptRoot 'components.ps1') -Cache $ComponentCache -Sources
        $upstream['NOTICE.md'] = Join-Path $root 'NOTICE.md'
        New-LumaArchive 'third-party-sources' ($upstream + $notices)
    }
}

foreach ($flavor in 'compact', 'portable') {
    $inputDirectory = Join-Path $stagingPath $flavor
    $items = $notices + @{
        'LICENSE' = Join-Path $root 'LICENSE'
        'NOTICE.md' = Join-Path $root 'NOTICE.md'
        '快速开始.md' = Join-Path $root 'docs/快速开始.md'
        'CHANGELOG.md' = Join-Path $root 'docs/CHANGELOG.md'
        'HARDWARE.md' = Join-Path $root 'docs/HARDWARE.md'
        'BOARDS.md' = Join-Path $root 'docs/BOARDS.md'
        'SCREEN.md' = Join-Path $root 'docs/SCREEN.md'
        'INTEGRATIONS.md' = Join-Path $root 'docs/INTEGRATIONS.md'
        'examples/scene.schema.json' = Join-Path $root 'docs/scene.schema.json'
    }
    if ($LocalTest) { $items['UNRELEASED.md'] = Join-Path $root 'docs/UNRELEASED.md' }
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
    New-LumaDistribution $flavor $items

    # Only the original signed driver setup is included in offline builds.
    if ($Offline) {
        $variant = if ($flavor -eq 'compact') { 'integrated' } else { 'full' }
        New-LumaDistribution $variant ($items + $offlineFiles)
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
        $key = [Path]::GetRelativePath($root, $item.FullName).Replace('\', '/')
        # Include only the empty virtual replay template, never generated HTML reports.
        if ($key -cne 'tests/Luma.DesktopTests/VirtualRig.html' -and
            $item.Extension -notin '.cs','.xaml','.csproj','.manifest','.ico','.md','.png','.json',
            '.hex','.txt','.ps1','.yml','.yaml') { continue }
        $source[$key] = $item.FullName
    }
}
# Only these unmodified, hash-pinned PawnIO modules are needed to rebuild the executable.
$requiredModules = 'SmbusPIIX4.bin', 'SmbusI801.bin', 'AMDFamily17.bin', 'IntelMSR.bin'
if ($manifest.Modules.Count -ne $requiredModules.Count) { throw 'Unexpected module count.' }
foreach ($name in $requiredModules) {
    $key = "src/Luma.Windows/Hardware/Modules/$name"
    $file = Get-Item -LiteralPath (Join-Path $root $key)
    $expected = @($manifest.Modules | Where-Object Path -CEQ $name)
    if ($expected.Count -ne 1 -or $file.Length -ne $expected[0].Size -or
        (Get-LumaHash $file.FullName) -ne $expected[0].Hash) { throw "Invalid embedded module $name" }
    $source[$key] = $file.FullName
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
