#Requires -Version 7.2
[CmdletBinding()]
param(
    [switch] $Package,
    [switch] $LocalTest,
    [switch] $Offline,
    [switch] $ThirdPartySources,
    [string] $ComponentCache,
    [switch] $Render,
    [switch] $Profile,
    [switch] $Probe,
    [ValidatePattern('^[0-9A-Fa-f]{40}$')]
    [string] $SignThumbprint,
    [Uri] $TimestampUrl = 'http://timestamp.digicert.com'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows) { throw 'WPF builds and desktop checks require Windows.' }
if ($Offline -and -not $Package) { throw '-Offline requires -Package.' }
if ($LocalTest -and -not $Package) { throw '-LocalTest requires -Package.' }
if ($ThirdPartySources -and -not $Offline) { throw '-ThirdPartySources requires -Offline.' }
if ($ComponentCache -and -not $Offline) { throw '-ComponentCache requires -Offline.' }

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$allocator = Join-Path $HOME '.codex/worker-budget/run.ps1'
$pwshPath = (Get-Command pwsh -CommandType Application | Select-Object -First 1).Source
$managed = Test-Path -LiteralPath $allocator -PathType Leaf

if ($SignThumbprint) {
    if (-not $Package) { throw 'Signing requires -Package.' }
    if (-not $TimestampUrl.IsAbsoluteUri -or $TimestampUrl.Scheme -notin 'http', 'https' -or $TimestampUrl.UserInfo) {
        throw 'Provide an HTTP(S) RFC 3161 timestamp URL without embedded credentials.'
    }
    $cert = Get-ChildItem -Path Cert:\CurrentUser\My -CodeSigningCert |
        Where-Object { $_.Thumbprint -eq $SignThumbprint -and $_.HasPrivateKey -and
            $_.NotBefore -le (Get-Date) -and $_.NotAfter -gt (Get-Date) } | Select-Object -First 1
    if (-not $cert) { throw 'No valid code-signing certificate with that thumbprint and private key in CurrentUser\My.' }
    $kits = Join-Path $([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits/10/bin'
    $signTool = Get-ChildItem -Path (Join-Path $kits '10.*/x64/signtool.exe') -File |
        Sort-Object { [Version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
    if (-not $signTool) { throw 'Install the Windows SDK signing tools before using -SignThumbprint.' }
}

# Only the lightweight orchestrator runs outside of the shared budget. On a managed
# workstation every build, test and packaging process must acquire its own slots.
function Invoke-LumaProcess([int] $Slots, [string] $Tool, [string[]] $Arguments) {
    if ($managed) {
        & $pwshPath -NoProfile -File $allocator $Slots $Tool @Arguments
    } else {
        & $Tool @Arguments
    }
    if ($LASTEXITCODE -ne 0) { throw "$Tool failed with exit code $LASTEXITCODE." }
}

Push-Location -LiteralPath $root
try {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_PROCESSOR_COUNT = '2'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $local = Join-Path $root '.tools/dotnet/dotnet.exe'
    if (Test-Path -LiteralPath $local -PathType Leaf) {
        $sdk = $local
        $env:DOTNET_ROOT = Split-Path -Parent $sdk
        $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
        $env:DOTNET_CLI_HOME = Join-Path $root '.tools/home'
        $env:NUGET_PACKAGES = Join-Path $root '.tools/packages'
        $env:NUGET_HTTP_CACHE_PATH = Join-Path $root '.tools/http'
        $env:TEMP = $env:TMP = [IO.Directory]::CreateDirectory((Join-Path $root '.tools/tmp')).FullName
    } else {
        $sdk = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    }

    $common = @('-c', 'Release', '/m:1', '/nr:false', '/p:UseSharedCompilation=false',
        '/p:BuildInParallel=false', '/p:RestoreDisableParallel=true')
    $desktopTests = 'tests/Luma.DesktopTests/bin/Release/net10.0-windows10.0.26100.0/Luma.DesktopTests.dll'
    $staging = Join-Path $root ('artifacts/publish/' + [Guid]::NewGuid().ToString('N'))
    foreach ($flavor in 'compact', 'portable') {
        $isCompact = $flavor -eq 'compact'
        $standalone = (-not $isCompact).ToString().ToLowerInvariant()
        $buildArgs = $common + @('/p:LumaCompact=' + $isCompact.ToString().ToLowerInvariant())
        Write-Host "Building and testing $flavor"
        Invoke-LumaProcess 4 $sdk (@('build', 'Luma.slnx') + $buildArgs)
        if ($isCompact) {
            Invoke-LumaProcess 3 $sdk @('tests/Luma.Tests/bin/Release/net10.0/Luma.Tests.dll')
        }
        Invoke-LumaProcess 4 $sdk @($desktopTests, '--test')
        if (-not $isCompact) {
            # Keep process-wide WPF input, theme and font caches from the UI tests
            # out of the screenshot and profiling runs.
            if ($Probe) { Invoke-LumaProcess 4 $sdk @($desktopTests, '--probe') }
            if ($Render) { Invoke-LumaProcess 4 $sdk @($desktopTests, '--render') }
            if ($Profile) { Invoke-LumaProcess 4 $sdk @($desktopTests, '--draw-profile', '--profile') }
        }
        if ($Package) {
            # Compress the distribution ZIP once. Leave embedded assemblies
            # file-backed so the single-process desktop owner can map them
            # on demand rather than expanding the WPF runtime into private RAM.
            $publish = @('publish', 'src/Luma.Windows/Luma.Windows.csproj', '-r', 'win-x64',
                '--self-contained', $standalone, '/p:PublishSingleFile=true',
                '/p:IncludeNativeLibrariesForSelfExtract=false', '/p:EnableCompressionInSingleFile=false',
                '-o', (Join-Path $staging $flavor))
            Invoke-LumaProcess 4 $sdk ($publish + $buildArgs)
            if ($SignThumbprint) {
                $file = Join-Path $staging "$flavor/Luma.exe"
                Invoke-LumaProcess 2 $signTool.FullName @('sign', '/s', 'My', '/sha1', $SignThumbprint,
                    '/fd', 'SHA256', '/tr', $TimestampUrl.AbsoluteUri, '/td', 'SHA256', '/d', 'Luma RGB', $file)
                Invoke-LumaProcess 2 $signTool.FullName @('verify', '/pa', '/all', '/tw', $file)
                $signed = Get-AuthenticodeSignature -LiteralPath $file
                if ($signed.Status -ne 'Valid' -or $signed.SignerCertificate.Thumbprint -ne $SignThumbprint -or
                    -not $signed.TimeStamperCertificate) { throw "Signature or timestamp verification failed for $flavor." }
            }
        }
    }
    if ($Package) {
        if (-not $SignThumbprint) { Write-Warning 'Local unsigned build. No verified publisher. SmartScreen may warn.' }
        $env:DOTNET_PROCESSOR_COUNT = '1'
        $archive = @('-NoProfile', '-File', 'scripts/package.ps1', '-Staging', $staging)
        if ($LocalTest) { $archive += '-LocalTest' }
        if ($Offline) {
            $archive += '-Offline'
            if ($ThirdPartySources) { $archive += '-ThirdPartySources' }
            if ($ComponentCache) { $archive += @('-ComponentCache', $ComponentCache) }
        }
        Invoke-LumaProcess 1 $pwshPath $archive
        if ($Offline) {
            # Verify only the shipped driver and the embedded native manifest.
            $components = Join-Path $root $(if ($LocalTest) { 'artifacts/local-test/full/Components' } else { 'dist/full/Components' })
            Invoke-LumaProcess 4 $sdk @($desktopTests, '--verify-components', $components, '--driver-only')
        }
    }
    Write-Host 'Luma checks passed.'
} finally {
    Pop-Location
}
