#Requires -Version 7.2
# Called by build.ps1 after both publishes. Compression and verification are sequential.
using namespace System.IO
using namespace System.IO.Compression
using namespace System.Security.Cryptography
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $Staging, [switch] $Offline, [string] $ComponentCache, [switch] $ThirdPartySources)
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

if ($Offline) {
    if (-not $ComponentCache) { $ComponentCache = Join-Path $root '.tools/official' }
    $offlineFiles = & (Join-Path $PSScriptRoot 'components.ps1') -Cache $ComponentCache
    $manifest = [File]::ReadAllText((Join-Path $root 'src/Luma.Windows/Hardware/Components.json')) | ConvertFrom-Json
    $required = @('Components/manifest.json', 'licenses/OpenRGB-GPL-2.0.txt',
        "Components/$($manifest.Engine.Name)", "Components/$($manifest.Driver.Name)")
    foreach ($name in $required) {
        if (-not $offlineFiles.ContainsKey($name)) { throw "Missing offline component: $name" }
    }
    foreach ($license in 'Hardware.txt', 'Qt.txt', 'DirectXShaderCompiler.txt') {
        $offlineFiles["licenses/$license"] = Join-Path $root "docs/licenses/$license"
    }
    if ($ThirdPartySources) {
        $upstream = & (Join-Path $PSScriptRoot 'components.ps1') -Cache $ComponentCache -Sources
        $upstream['NOTICE.md'] = Join-Path $root 'NOTICE.md'
        foreach ($key in $offlineFiles.Keys) {
            if ($key.StartsWith('licenses/')) { $upstream[$key] = $offlineFiles[$key] }
        }
        New-LumaArchive 'third-party-sources' $upstream
    }
}

foreach ($flavor in 'compact', 'portable') {
    $inputDirectory = Join-Path $stagingPath $flavor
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
    New-LumaDistribution $flavor $items

    # Keep both vendor installers intact and separate from the Luma executable.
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
