#Requires -Version 7.2
using namespace System.IO
using namespace System.IO.Compression
using namespace System.Security.Cryptography
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Join-Path $PSScriptRoot ("../artifacts/release-checks/" + [Guid]::NewGuid().ToString('N'))
$dist = [Directory]::CreateDirectory((Join-Path $root 'dist')).FullName
$scripts = [Directory]::CreateDirectory((Join-Path $root 'scripts')).FullName
$notes = [Directory]::CreateDirectory((Join-Path $root 'docs/releases')).FullName
$release = Join-Path $scripts 'release.ps1'
[File]::Copy((Join-Path $PSScriptRoot '../scripts/release.ps1'), $release)
[File]::WriteAllText((Join-Path $root 'Directory.Build.props'),
    '<Project><PropertyGroup><Version>1.3.0</Version></PropertyGroup></Project>')
$sha = 'a' * 40
$mock = @{ latest = 'v1.2.9'; head = $sha; refs = @(); releases = @(); uploads = 0; published = 0; fail = 0 }

# Tests run in a standalone PowerShell process. Hide native applications while
# exercising Publish so an incorrect mock cannot call the real GitHub CLI.
function gh {
    $global:LASTEXITCODE = 0
    if ($args[0] -eq 'release' -and $args[1] -eq 'upload') {
        $mock.uploads++
        if ($mock.uploads -eq $mock.fail) { $global:LASTEXITCODE = 1; return }
        $mock.releases[0].assets += @{
            name = [Path]::GetFileName($args[3]); state = 'uploaded'
            digest = 'sha256:' + (Get-FileHash -LiteralPath $args[3]).Hash.ToLowerInvariant()
        }
        return
    }
    if ($args[0] -ne 'api') { throw 'Unexpected GitHub CLI call.' }
    switch -Exact ($args[1]) {
        'repos/fnyfree/luma-rgb/releases/latest' { return "{`"tag_name`":`"$($mock.latest)`"}" }
        'repos/fnyfree/luma-rgb/git/ref/heads/main' { return "{`"object`":{`"sha`":`"$($mock.head)`"}}" }
        'repos/fnyfree/luma-rgb/git/matching-refs/tags/v1.3.0' { return ConvertTo-Json -InputObject $mock.refs }
        'repos/fnyfree/luma-rgb/git/ref/tags/v1.3.0' { return "{`"object`":{`"sha`":`"$($mock.head)`"}}" }
        'repos/fnyfree/luma-rgb/releases?per_page=100' { return ConvertTo-Json -InputObject $mock.releases -Depth 8 }
        'repos/fnyfree/luma-rgb/releases' {
            $new = $input | ConvertFrom-Json -AsHashtable
            if (-not $new.draft -or $new.target_commitish -cne $mock.head) { throw 'Expected a draft at main.' }
            $mock.releases = @($new + @{ id = 42; author = @{login = 'github-actions[bot]'}; assets = @() })
            return ConvertTo-Json -InputObject $mock.releases[0] -Depth 8
        }
        'repos/fnyfree/luma-rgb/releases/42' {
            if ($args -contains 'PATCH') {
                if ($args -notcontains 'draft=false' -or $args -notcontains 'make_latest=true' -or
                    $mock.releases[0].assets.Count -ne 8) { throw 'Incomplete release.' }
                $mock.published++
                $mock.latest = $mock.releases[0].tag_name
                return
            }
            return ConvertTo-Json -InputObject $mock.releases[0] -Depth 8
        }
        default { throw "Unexpected API: $args" }
    }
}

function Assert-Rejected([scriptblock] $Run, [string] $Reason) {
    try { & $Run 6> $null }
    catch { if ($_.Exception.Message -notmatch $Reason) { throw }; return }
    throw "Expected refusal: $Reason"
}

function Assert-Plan([string] $Expected) {
    [File]::WriteAllText($env:GITHUB_OUTPUT, '')
    & $release -Mode Plan 6> $null
    if ([File]::ReadAllText($env:GITHUB_OUTPUT).Trim() -cne "ready=$Expected") { throw "Expected ready=$Expected" }
}

$saved = @{}
foreach ($key in 'PATH','GITHUB_OUTPUT','GITHUB_SHA','GITHUB_EVENT_NAME','GITHUB_REF','GITHUB_REPOSITORY') {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key)
}
try {
    $env:PATH = ''
    $env:GITHUB_OUTPUT = Join-Path $root 'plan.txt'
    $env:GITHUB_SHA = $sha
    $env:GITHUB_EVENT_NAME = 'pull_request'
    $env:GITHUB_REF = 'refs/heads/main'
    $env:GITHUB_REPOSITORY = 'fnyfree/luma-rgb'
    Assert-Rejected { & $release -Mode Publish } 'Only a main-branch'
    $env:GITHUB_EVENT_NAME = 'push'
    $env:GITHUB_REF = 'refs/heads/test'
    Assert-Rejected { & $release -Mode Publish } 'Only a main-branch'
    $env:GITHUB_REF = 'refs/heads/main'
    Assert-Plan 'false'
    [File]::WriteAllText((Join-Path $notes 'v1.3.0.md'), "# Luma RGB 1.2.9`n`n旧版")
    Assert-Rejected { & $release -Mode Plan } 'Missing title'
    $notesFile = Join-Path $notes 'v1.3.0.md'
    [File]::WriteAllText($notesFile, "# Luma RGB 1.3.0 · 测试`n`n测试发布")
    $mock.latest = 'v1.10.0'
    Assert-Plan 'false'
    $mock.latest = 'v1.2.9'
    $mock.head = 'b' * 40
    Assert-Plan 'false'
    $mock.head = $sha
    # The notes are the release page: no download section, an incomplete one or links to an
    # older tag are refused before anything is built.
    $assets = 'Luma-RGB-win-x64-full.zip', 'Luma-RGB-win-x64-portable.zip', 'Luma-RGB-win-x64-integrated.zip',
        'Luma-RGB-win-x64-compact.zip', 'SHA256SUMS.txt', 'EXECUTABLES.sha256',
        'Luma-RGB-1.3.0-source.zip', 'Luma-RGB-1.3.0-third-party-sources.zip'
    $page = { param([string[]] $Files = $assets, $tag = 'v1.3.0')
        "# Luma RGB 1.3.0 · 测试`n`n测试发布`n`n" + (($Files | ForEach-Object {
            "https://github.com/fnyfree/luma-rgb/releases/download/$tag/$_" }) -join ' ') }
    Assert-Rejected { & $release -Mode Plan } 'Missing download link'
    [File]::WriteAllText($notesFile, (& $page $assets[1..7]))
    Assert-Rejected { & $release -Mode Plan } 'Missing download link for Luma-RGB-win-x64-full.zip'
    [File]::WriteAllText($notesFile, (& $page -tag 'v1.2.9'))
    Assert-Rejected { & $release -Mode Plan } 'Missing download link'
    # Only what the release page shows counts: a title or an HTML comment is not a
    # download section. One stale link among the right ones is stopped before a build.
    $listed = ((& $page) -split "`n`n")[-1]
    [File]::WriteAllText($notesFile, "# Luma RGB 1.3.0 · 测试 $listed`n`n测试发布")
    Assert-Rejected { & $release -Mode Plan } 'Missing download link'
    [File]::WriteAllText($notesFile, "# Luma RGB 1.3.0 · 测试`n`n<!--`n$listed`n-->`n`n测试发布")
    Assert-Rejected { & $release -Mode Plan } 'Missing download link'
    # Keep seven working links. Only a link in the body can supply the eighth.
    $seven = (& $page ($assets -cne 'EXECUTABLES.sha256')) + "`n`n"
    $exe = 'https://github.com/fnyfree/luma-rgb/releases/download/v1.3.0/EXECUTABLES.sha256'
    $definition = "[exe]: $exe"
    foreach ($hidden in $definition, "~~~`n$exe`n~~~", "    $exe", "``$exe``", "![image]($exe)",
            "[$exe](https://example.com)", "[]($exe)", "[ ]($exe)", "[<!--hidden-->]($exe)") {
        [File]::WriteAllText($notesFile, $seven + $hidden)
        foreach ($mode in 'Plan', 'Check', 'Publish') {
            Assert-Rejected { & $release -Mode $mode } 'Missing download link for EXECUTABLES.sha256'
        }
    }
    foreach ($visible in "[清单]($exe)", "[**清单**]($exe)", "[清单][exe]`n`n$definition", "<$exe>") {
        [File]::WriteAllText($notesFile, $seven + $visible)
        Assert-Plan 'true'
    }
    $old = $definition.Replace('v1.3.0', 'v1.2.9')
    [File]::WriteAllText($notesFile, (& $page) + "`n`n$old")
    Assert-Plan 'true'
    [File]::WriteAllText($notesFile, (& $page) + "`n`n[过期清单][exe]`n`n$old")
    Assert-Rejected { & $release -Mode Plan } 'Outdated download'
    [File]::WriteAllText($notesFile, (& $page) +
        ' https://github.com/fnyfree/luma-rgb/releases/download/v1.2.9/SHA256SUMS.txt')
    Assert-Rejected { & $release -Mode Plan } 'Outdated download'
    [File]::WriteAllText($notesFile, (& $page))
    Assert-Plan 'true'

    $bytes = [byte[]](1,2,3)
    $hash = [Convert]::ToHexString([SHA256]::HashData($bytes)).ToLowerInvariant()
    $programs = @()
    $sums = foreach ($type in 'full','integrated','compact','portable','source','third-party-sources') {
        $archive = if ($type.EndsWith('source') -or $type.EndsWith('sources')) { $type } else { "win-x64-$type" }
        $folder = "Luma-RGB-1.3.0-$archive"
        $file = Join-Path $dist "$folder.zip"
        $zip = [ZipFile]::Open($file, [ZipArchiveMode]::Create)
        try {
            if ($archive -ne $type) {
                $programs += "$hash  $type/Luma.exe"
                $stream = $zip.CreateEntry("$folder/Luma.exe").Open()
                try { $stream.Write($bytes) } finally { $stream.Dispose() }
            }
        } finally { $zip.Dispose() }
        "$((Get-FileHash -LiteralPath $file).Hash.ToLowerInvariant())  $folder.zip"
    }
    $manifest = Join-Path $dist 'SHA256SUMS.txt'
    [File]::WriteAllLines((Join-Path $dist 'EXECUTABLES.sha256'), [string[]]$programs)
    [File]::WriteAllLines($manifest, [string[]]$sums[0..4])
    Assert-Rejected { & $release -Mode Publish } 'Expected six archives'
    [File]::WriteAllLines($manifest, [string[]]($sums -replace '^[a-f0-9]{64}', ('0' * 64)))
    Assert-Rejected { & $release -Mode Publish } 'Archive checksum mismatch'
    [File]::WriteAllLines($manifest, [string[]]$sums)
    [File]::WriteAllLines((Join-Path $dist 'EXECUTABLES.sha256'), [string[]]($programs -replace $hash, ('0' * 64)))
    Assert-Rejected { & $release -Mode Check } 'Wrong executable'
    [File]::WriteAllLines((Join-Path $dist 'EXECUTABLES.sha256'), [string[]]$programs)
    $mock.refs = @(@{ref = 'refs/tags/v1.3.0'; object = @{sha = 'b' * 40}})
    Assert-Rejected { & $release -Mode Publish } 'points elsewhere'
    $mock.refs = @()
    $mock.fail = 3
    Assert-Rejected { & $release -Mode Publish } 'Upload failed'
    if ($mock.published -ne 0 -or $mock.releases[0].assets.Count -ne 2) { throw 'Partial publication.' }
    $mock.releases[0].author.login = 'someone'
    Assert-Rejected { & $release -Mode Publish } 'unrelated release'
    $mock.releases[0].author.login = 'github-actions[bot]'
    $good = $mock.releases[0].assets[0].digest
    $mock.releases[0].assets[0].digest = 'sha256:bad'
    Assert-Rejected { & $release -Mode Publish } 'Unexpected release file'
    $mock.releases[0].assets[0].digest = $good
    & $release -Mode Publish 6> $null
    Assert-Plan 'false'
    & $release -Mode Publish 6> $null
    if ($mock.published -ne 1 -or $mock.uploads -ne 9) { throw 'Duplicate release or upload.' }
    Write-Host 'Offline release checks passed.'
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
}
