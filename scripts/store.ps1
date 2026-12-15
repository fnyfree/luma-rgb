#Requires -Version 7.2
# Creates an unsigned input to Store submission. Never installs, signs or uploads a package.
[CmdletBinding(DefaultParameterSetName='Check')]
param(
    [Parameter(Mandatory, ParameterSetName='Check')] [switch] $Check,
    [Parameter(Mandatory, ParameterSetName='Prepare')] [ValidatePattern('^[a-zA-Z0-9.-]{3,50}$')] [string] $IdentityName,
    [Parameter(Mandatory, ParameterSetName='Prepare')] [ValidatePattern('^CN=.+$')] [string] $Publisher,
    [Parameter(Mandatory, ParameterSetName='Prepare')] [ValidateNotNullOrEmpty()] [string] $PublisherDisplayName
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows) { throw 'The Windows SDK is required.' }

if ($PSCmdlet.ParameterSetName -eq 'Check') {
    if (-not $Check) { throw 'Use -Check for a local package test.' }
    $IdentityName = 'LumaRGB.PackageCheck'
    $Publisher = 'CN=Luma RGB Package Check'
    $PublisherDisplayName = 'Local package check'
} elseif ($IdentityName -eq 'LumaRGB.PackageCheck' -or $Publisher -eq 'CN=Luma RGB Package Check') {
    throw 'Use the actual app identity from Partner Center.'
}
if ($PublisherDisplayName -match '[\x00-\x1f]' -or $Publisher -match '[\x00-\x1f]' -or
    [string]::IsNullOrWhiteSpace($PublisherDisplayName)) { throw 'Invalid publisher name.' }
[void][Security.Cryptography.X509Certificates.X500DistinguishedName]::new($Publisher)

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$kits = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits/10/bin'
$sdk = Get-ChildItem -Path (Join-Path $kits '10.*/x64/makeappx.exe') -File |
    Where-Object { [Version]$_.Directory.Parent.Name -ge [Version]'10.0.22000.0' } |
    Sort-Object { [Version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (-not $sdk) { throw 'Install the Windows 11 SDK with MakeAppx.exe.' }
$pwshPath = (Get-Command pwsh -CommandType Application | Select-Object -First 1).Source
$allocator = Join-Path $HOME '.codex/worker-budget/run.ps1'
$env:DOTNET_PROCESSOR_COUNT = '1'

function Invoke-StoreProcess([string] $Tool, [string[]] $Arguments) {
    if (Test-Path -LiteralPath $allocator -PathType Leaf) {
        & $pwshPath -NoProfile -File $allocator 1 $Tool @Arguments
    } else {
        & $Tool @Arguments
    }
    if ($LASTEXITCODE -ne 0) { throw "$Tool failed with exit code $LASTEXITCODE." }
}

Push-Location -LiteralPath $root
try {
    $run = [Guid]::NewGuid().ToString('N')
    $dir = Join-Path $root "artifacts/store/$run"
    $layout = Join-Path $dir 'files'
    $file = Join-Path $dir 'Luma-RGB.msix'
    $stage = @('-NoProfile', '-File', 'scripts/store-layout.ps1', '-Run', $run)
    Invoke-StoreProcess $pwshPath ($stage + @('-IdentityName', $IdentityName, '-Publisher', $Publisher,
        '-PublisherDisplayName', $PublisherDisplayName))
    Invoke-StoreProcess $sdk.FullName @('pack', '/np', '/h', 'SHA256', '/d', $layout, '/p', $file)
    Invoke-StoreProcess $pwshPath ($stage + @('-Verify'))
    if ($Check) {
        Write-Host 'Packaging check only. The test identity cannot be used for distribution.'
    } else {
        Write-Host 'For Partner Center review only. Not signed by Microsoft or ready for installation.'
    }
    Write-Host "Unsigned MSIX: $file"
} finally { Pop-Location }
