#Requires -Version 7.2
using namespace System.IO
using namespace System.IO.Compression
using namespace System.Security.Cryptography
# Internal worker for store.ps1. Only known portable binaries and notices enter the package.
[CmdletBinding(DefaultParameterSetName='Prepare')]
param(
    [Parameter(Mandatory)] [ValidatePattern('^[0-9a-f]{32}$')] [string] $Run,
    [Parameter(Mandatory, ParameterSetName='Prepare')] [string] $IdentityName,
    [Parameter(Mandatory, ParameterSetName='Prepare')] [string] $Publisher,
    [Parameter(Mandatory, ParameterSetName='Prepare')] [string] $PublisherDisplayName,
    [Parameter(Mandatory, ParameterSetName='Verify')] [switch] $Verify
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = [Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dir = Join-Path $root "artifacts/store/$Run"
$layout = Join-Path $dir 'files'
$msix = Join-Path $dir 'Luma-RGB.msix'
$files = @('Luma.exe', 'D3DCompiler_47_cor3.dll', 'PenImc_cor3.dll', 'PresentationNative_cor3.dll',
    'vcruntime140_cor3.dll', 'wpfgfx_cor3.dll', 'LICENSE', 'NOTICE.md', 'licenses/dotnet-LICENSE.txt',
    'licenses/dotnet-THIRD-PARTY-NOTICES.txt', 'licenses/windowsdesktop-LICENSE.txt',
    'licenses/Hardware.txt', 'licenses/PawnIO-GPL-2.0.txt', 'licenses/PawnIO.Modules-LGPL-2.1.txt')
$logos = @{ 'Square44x44Logo' = 44; 'Square150x150Logo' = 150; 'StoreLogo' = 50 }

function Get-StoreDigest([string] $Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

if ($Verify) {
    $names = $files + @('AppxManifest.xml') + @($logos.Keys | ForEach-Object { "Assets/$_.png" })
    $archive = [ZipFile]::OpenRead($msix)
    try {
        $entries = @($archive.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
        $expected = $names + @('AppxBlockMap.xml', '[Content_Types].xml')
        if ($entries.Length -ne $expected.Length -or (Compare-Object $expected $entries -CaseSensitive)) {
            throw 'MSIX contains unexpected, missing or duplicate files.'
        }
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName.Replace('\', '/')
            if ($name -notin $names) { continue }
            $stream = $entry.Open()
            try { $hash = [Convert]::ToHexString([SHA256]::HashData($stream)) }
            finally { $stream.Dispose() }
            if ($hash -ne (Get-StoreDigest (Join-Path $layout $name))) { throw "Incorrect MSIX content: $name" }
        }
    } finally { $archive.Dispose() }
    $manifest = [xml][File]::ReadAllText((Join-Path $layout 'AppxManifest.xml'))
    $app = $manifest.Package.Applications.Application
    $ext = $app.Extensions.Extension
    if ($app.Executable -cne 'Luma.exe' -or $ext.Executable -cne 'Luma.exe' -or
        $ext.Category -cne 'windows.startupTask' -or $ext.StartupTask.Enabled -cne 'false' -or
        $ext.GetAttribute('Parameters', 'http://schemas.microsoft.com/appx/manifest/uap/windows10/10') -cne '--tray' -or
        $manifest.Package.Capabilities.ChildNodes.Count -ne 1 -or
        $manifest.Package.Capabilities.Capability.Name -cne 'runFullTrust') { throw 'Unexpected activation or capabilities.' }
    $hash = Get-StoreDigest $msix
    [File]::WriteAllText((Join-Path $dir 'MSIX.sha256'), "$hash  Luma-RGB.msix" + [Environment]::NewLine)
    Write-Host "Verified all $($names.Length) MSIX payload files, restricted capability and disabled startup task."
    return
}

if (Test-Path -LiteralPath $dir) { throw 'Use a new staging directory.' }
$version = ([xml][File]::ReadAllText((Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup[0].Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-component version.' }
$title = "Luma-RGB-$version-win-x64-portable"
$zip = Join-Path $root "dist/$title.zip"
if (-not [File]::Exists($zip) -or [File]::ReadAllLines((Join-Path $root 'dist/SHA256SUMS.txt')) -cnotcontains
    "$(Get-StoreDigest $zip)  $title.zip") { throw 'Build and verify the portable ZIP using scripts/build.ps1 -Package first.' }
$archive = [ZipFile]::OpenRead($zip)
try {
    foreach ($name in $files) {
        $entry = $archive.GetEntry("$title/$name")
        if ($null -eq $entry -or $entry.Length -gt 200MB) { throw "Invalid portable file: $name" }
        $to = Join-Path $layout $name
        [void][Directory]::CreateDirectory([Path]::GetDirectoryName($to))
        [ZipFileExtensions]::ExtractToFile($entry, $to)
    }
} finally { $archive.Dispose() }
$exe = Join-Path $layout 'Luma.exe'
if ([File]::ReadAllLines((Join-Path $root 'dist/EXECUTABLES.sha256')) -cnotcontains
    "$(Get-StoreDigest $exe)  portable/Luma.exe") { throw 'Portable executable checksum mismatch.' }
if ((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -ne $version) { throw 'Stale executable version.' }

$manifest = [xml][File]::ReadAllText((Join-Path $root 'scripts/Store.manifest'))
$manifest.Package.Identity.SetAttribute('Name', $IdentityName)
$manifest.Package.Identity.SetAttribute('Publisher', $Publisher)
$manifest.Package.Identity.SetAttribute('Version', "$version.0")
$manifest.Package.Properties.PublisherDisplayName = $PublisherDisplayName
$manifest.Save((Join-Path $layout 'AppxManifest.xml'))

$assets = [Directory]::CreateDirectory((Join-Path $layout 'Assets')).FullName
Add-Type -AssemblyName System.Drawing
$icon = [Drawing.Icon]::new((Join-Path $root 'src/Luma.Windows/Assets/Luma.ico'), 256, 256)
try {
    $source = $icon.ToBitmap()
    try {
        foreach ($item in $logos.GetEnumerator()) {
            $size = $item.Value
            $target = [Drawing.Bitmap]::new($size, $size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
            try {
                $g = [Drawing.Graphics]::FromImage($target)
                try {
                    $g.Clear([Drawing.Color]::Transparent)
                    $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                    $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                    $g.DrawImage($source, 0, 0, $size, $size)
                } finally { $g.Dispose() }
                $target.Save((Join-Path $assets "$($item.Key).png"), [Drawing.Imaging.ImageFormat]::Png)
            } finally { $target.Dispose() }
        }
    } finally { $source.Dispose() }
} finally { $icon.Dispose() }
Write-Host "Staged Luma RGB $version.0 using the verified portable build."
