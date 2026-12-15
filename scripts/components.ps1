#Requires -Version 7.2
# An opt-in fetch for build machines. No installers are launched by this script.
[CmdletBinding()]
param([string] $Cache = (Join-Path $PSScriptRoot '../.tools/official'), [switch] $Fetch, [switch] $Sources)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$env:DOTNET_PROCESSOR_COUNT = '1'
$cacheRoot = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($Cache)).FullName
if ((Get-Item -LiteralPath $cacheRoot).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw 'Refusing to write into a linked component directory.'
}
$manifest = Join-Path $PSScriptRoot '../src/Luma.Windows/Hardware/Components.json'
$data = Get-Content -LiteralPath $manifest -Encoding utf8 -Raw | ConvertFrom-Json
$files = @{}
$license = [pscustomobject]@{
    Name = 'LICENSE'
    Size = 18042
    Hash = '7687B2F71C25336B0273F5C175286EBBC12D89ADD925B2F6C333E51FA3B1782D'
    Url = 'https://raw.githubusercontent.com/CalcProgrammer1/OpenRGB/8e16de27858cf2be6af54a33ce003df74cb9fd3e/LICENSE'
}

function Confirm-LumaAsset([string] $File, $Info) {
    $item = Get-Item -LiteralPath $File
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -ne $Info.Size -or
        (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash -cne $Info.Hash) {
        throw "Integrity check failed for $($Info.Name)."
    }
}

$entries = @($data.Engine, $data.Driver, $license)
$origins = @('github.com', 'codeberg.org', 'raw.githubusercontent.com')
if ($Sources) {
    $manifest = Join-Path $PSScriptRoot 'third-party-sources.json'
    $entries = Get-Content -LiteralPath $manifest -Encoding utf8 -Raw | ConvertFrom-Json -NoEnumerate
    $origins = @('codeload.github.com', 'gitlab.com', 'download.qt.io')
    if (-not $entries.Count) { throw 'Empty upstream source manifest.' }
}

foreach ($entry in $entries) {
    if ($entry.Name -ne [IO.Path]::GetFileName($entry.Name) -or $entry.Name -notmatch '^[\w][\w.-]+$' -or
        ($Sources -and ($entry.Name -notmatch '\.tar\.(gz|xz)$' -or $files.ContainsKey($entry.Name)))) {
        throw 'Invalid component file name.'
    }
    $file = Join-Path $cacheRoot $entry.Name
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) {
        if (-not $Fetch) { throw "Missing $file. Run scripts/components.ps1 -Fetch to populate the cache." }
        $uri = [Uri]$entry.Url
        if ($uri.Scheme -ne 'https' -or $uri.Host -notin $origins -or $uri.UserInfo) {
            throw 'Unexpected vendor origin.'
        }
        $temporary = Join-Path $cacheRoot ("$([Guid]::NewGuid().ToString('N')).partial")
        try {
            Invoke-WebRequest -Uri $uri -OutFile $temporary -TimeoutSec 240
            Confirm-LumaAsset $temporary $entry
            [IO.File]::Move($temporary, $file, $false)
        } finally {
            if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
        }
    }
    Confirm-LumaAsset $file $entry
    if ($entry.Name -eq $data.Driver.Name) {
        $signature = Get-AuthenticodeSignature -LiteralPath $file
        if ($signature.Status -ne 'Valid' -or
            $signature.SignerCertificate.Thumbprint -ne 'F380DCC9F706E2756A5047B832FFE719E1BC35F5') {
            throw 'PawnIO installer Authenticode signature did not validate.'
        }
    }
    if ($Sources) { $files[$entry.Name] = $file }
    elseif ($entry.Name -eq $license.Name) { $files['licenses/OpenRGB-GPL-2.0.txt'] = $file }
    else { $files["Components/$($entry.Name)"] = $file }
    Write-Host "Verified $($entry.Name) $($entry.Size) bytes"
}
if ($Sources) { $files['third-party-sources.json'] = $manifest }
else { $files['Components/manifest.json'] = $manifest }
return $files
