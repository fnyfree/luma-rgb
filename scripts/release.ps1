#Requires -Version 7.2
# The default mode only checks local files. The main-branch job alone can publish.
using namespace System.IO
using namespace System.IO.Compression
using namespace System.Security.Cryptography
[CmdletBinding()]
param(
    [ValidateSet('Plan', 'Check', 'Publish')] [string] $Mode = 'Check',
    [string] $Dist = (Join-Path $PSScriptRoot '../dist')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = 'fnyfree/luma-rgb'
$root = [Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$version = ([xml][File]::ReadAllText((Join-Path $root 'Directory.Build.props'))).SelectSingleNode(
    '/Project/PropertyGroup/Version').InnerText
$pattern = '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$'
if ($version -cnotmatch $pattern) { throw 'Expected a stable major.minor.patch version.' }
$tag = "v$version"
$notes = Join-Path $root "docs/releases/$tag.md"
$sha = $env:GITHUB_SHA

function Invoke-GitHubApi([string] $Path, [hashtable] $Data) {
    if ($Data) {
        $json = $Data | ConvertTo-Json -Compress
        $reply = $json | gh api "repos/$repo/$Path" --method POST --input -
    } else {
        $reply = gh api "repos/$repo/$Path"
    }
    if ($LASTEXITCODE) { throw "GitHub API failed for $Path." }
    return ($reply | ConvertFrom-Json -Depth 40 -NoEnumerate)
}

function Test-ReleaseCandidate {
    if (-not [File]::Exists($notes)) {
        Write-Host "Waiting for docs/releases/$tag.md."
        return $false
    }
    $latest = (Invoke-GitHubApi 'releases/latest').tag_name
    if (-not $latest.StartsWith('v') -or $latest.Substring(1) -cnotmatch $pattern) {
        throw "Unrecognized latest release: $latest"
    }
    if ([version]$version -le [version]$latest.Substring(1)) {
        Write-Host "Skipping $tag. Latest is $latest."
        return $false
    }
    if ((Invoke-GitHubApi 'git/ref/heads/main').object.sha -cne $sha) {
        Write-Host "Skipping a superseded main commit."
        return $false
    }
    return $true
}

if ($Mode -ne 'Check') {
    if ($env:GITHUB_REPOSITORY -cne $repo -or $env:GITHUB_REF -cne 'refs/heads/main' -or
        $env:GITHUB_EVENT_NAME -cnotin 'push','workflow_dispatch' -or $sha -cnotmatch '^[0-9a-f]{40}$') {
        throw 'Only a main-branch run of the upstream repository can release.'
    }
    $ready = Test-ReleaseCandidate
    if (-not $ready) {
        if ($Mode -eq 'Plan') { 'ready=false' >> $env:GITHUB_OUTPUT }
        return
    }
}

$body = [File]::ReadAllText($notes).Replace("`r`n","`n").Trim()
$heading, $text = $body -split "`n", 2
if ($heading -cnotmatch ('^# Luma RGB ' + [regex]::Escape($version) + '( |$)') -or
    [string]::IsNullOrWhiteSpace($text)) { throw "Missing title or release notes for $tag." }
$title = $heading.Substring(2).Replace("Luma RGB $version", "Luma RGB $tag")
$text = $text.Trim()
# The notes are the release page. Every file this release publishes must be linked
# from the current tag, so none goes out with an empty, incomplete or stale download section.
# The page shows the text without its title and never shows an HTML comment, so only a
# link a reader can reach counts. A link to an older tag is refused as early as Plan.
$linkPattern = 'https://github\.com/fnyfree/luma-rgb/releases/download/([^/]+)/([^\s)]+)'
$shown = [regex]::Replace($text, '<!--.*?-->', '', [System.Text.RegularExpressions.RegexOptions]::Singleline)
$links = @([regex]::Matches($shown, $linkPattern) | ForEach-Object { $_.Groups[1].Value + '/' + $_.Groups[2].Value })
foreach ($asset in 'Luma-RGB-win-x64-full.zip', 'Luma-RGB-win-x64-portable.zip', 'Luma-RGB-win-x64-integrated.zip',
        'Luma-RGB-win-x64-compact.zip', 'SHA256SUMS.txt', 'EXECUTABLES.sha256',
        "Luma-RGB-$version-source.zip", "Luma-RGB-$version-third-party-sources.zip") {
    if ($links -cnotcontains "$tag/$asset") { throw "Missing download link for $asset in docs/releases/$tag.md." }
}
foreach ($link in [regex]::Matches($shown, $linkPattern)) {
    if ($link.Groups[1].Value -cne $tag) { throw "Outdated download in release notes: $($link.Value)" }
}
if ($Mode -eq 'Plan') {
    'ready=true' >> $env:GITHUB_OUTPUT
    Write-Host "Preparing $tag for $sha."
    return
}

# The build keeps versioned archives for local use. GitHub's latest/download URLs
# require a stable asset name. Keep the version in the tag and ZIP root folder.
$Dist = (Resolve-Path -LiteralPath $Dist).Path
$stage = [Directory]::CreateDirectory((Join-Path $root ('artifacts/release/' + [Guid]::NewGuid().ToString('N')))).FullName
$sums = [File]::ReadAllLines((Join-Path $Dist 'SHA256SUMS.txt'))
$programs = [File]::ReadAllLines((Join-Path $Dist 'EXECUTABLES.sha256'))
if ($sums.Length -ne 6 -or $programs.Length -ne 4) { throw 'Expected six archives and four executable hashes.' }
$publicSums = foreach ($suffix in 'win-x64-full','win-x64-portable','win-x64-integrated','win-x64-compact',
        'source','third-party-sources') {
    $folder = "Luma-RGB-$version-$suffix"
    $file = Join-Path $Dist "$folder.zip"
    $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($sums -cnotcontains "$hash  $folder.zip") { throw "Archive checksum mismatch: $folder" }
    $name = "$folder.zip"
    if ($suffix.StartsWith('win-x64-')) {
        $name = "Luma-RGB-$suffix.zip"
        $variant = $suffix.Substring(8)
        $zip = [ZipFile]::OpenRead($file)
        try {
            $stream = $zip.GetEntry("$folder/Luma.exe").Open()
            try { $exeHash = [Convert]::ToHexString([SHA256]::HashData($stream)).ToLowerInvariant() }
            finally { $stream.Dispose() }
            if ($programs -cnotcontains "$exeHash  $variant/Luma.exe") { throw "Wrong executable: $variant" }
        } finally { $zip.Dispose() }
    }
    [File]::Copy($file, (Join-Path $stage $name))
    "$hash  $name"
}
[File]::WriteAllLines((Join-Path $stage 'SHA256SUMS.txt'), $publicSums)
[File]::Copy((Join-Path $Dist 'EXECUTABLES.sha256'), (Join-Path $stage 'EXECUTABLES.sha256'))
$files = Get-ChildItem -LiteralPath $stage -File
$expected = @{}
foreach ($file in $files) {
    $expected[$file.Name] = 'sha256:' + (Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant()
}
foreach ($link in [regex]::Matches($shown, $linkPattern)) {
    if ($link.Groups[1].Value -cne $tag -or $link.Groups[2].Value -cnotin $expected.Keys) {
        throw "Outdated download in release notes: $($link.Value)"
    }
}
Write-Host "Verified release files for $tag in $stage"
if ($Mode -eq 'Check') { return }

function Assert-ReleaseDraft($Draft, [switch] $Complete) {
    if (-not $Draft.draft -or $Draft.prerelease -or $Draft.tag_name -cne $tag -or
        $Draft.target_commitish -cne $sha -or $Draft.author.login -cne 'github-actions[bot]' -or
        $Draft.name -cne $title -or $Draft.body.Replace("`r`n","`n").Trim() -cne $text) {
        throw "Refusing to modify an unrelated release for $tag."
    }
    $missing = $expected.Clone()
    foreach ($asset in $Draft.assets) {
        if ($asset.state -cne 'uploaded' -or $asset.name -cnotin $missing.Keys -or
            $asset.digest -cne $missing[$asset.name]) { throw "Unexpected release file: $($asset.name)" }
        $missing.Remove($asset.name)
    }
    if ($Complete -and $missing.Count) { throw 'Incomplete upload. Leaving release as a draft.' }
    return $missing
}

function Assert-Tag {
    $refs = Invoke-GitHubApi "git/matching-refs/tags/$tag"
    foreach ($ref in $refs) {
        if ($ref.ref -ceq "refs/tags/$tag" -and $ref.object.sha -cne $sha) {
            throw "Existing tag $tag points elsewhere. No tags were moved."
        }
    }
}

# Never overwrite a tag, published file or hand-prepared draft. A retry may fill
# missing files in this bot's own draft only for exactly the same build.
Assert-Tag
$matchesForTag = @((Invoke-GitHubApi 'releases?per_page=100') | Where-Object tag_name -CEQ $tag)
if ($matchesForTag.Count -gt 1) { throw "Ambiguous release for $tag." }
$draft = if ($matchesForTag.Count) { $matchesForTag[0] } else {
    Invoke-GitHubApi 'releases' @{
        tag_name = $tag; target_commitish = $sha; name = $title; body = $text; draft = $true; prerelease = $false
    }
}
$missing = Assert-ReleaseDraft $draft
foreach ($file in $files) {
    if (-not $missing.ContainsKey($file.Name)) { continue }
    gh release upload $tag $file.FullName --repo $repo
    if ($LASTEXITCODE) { throw "Upload failed: $($file.Name). Leaving release as a draft." }
}
$endpoint = "releases/$($draft.id)"
$null = Assert-ReleaseDraft (Invoke-GitHubApi $endpoint) -Complete
if (-not (Test-ReleaseCandidate)) { throw 'The release was superseded during upload. Left as a draft.' }
Assert-Tag
gh api "repos/$repo/$endpoint" --method PATCH -F draft=false -f make_latest=true --silent
if ($LASTEXITCODE) { throw 'Could not publish the verified draft.' }
if ((Invoke-GitHubApi 'releases/latest').tag_name -cne $tag -or
    (Invoke-GitHubApi "git/ref/tags/$tag").object.sha -cne $sha) { throw "Verify latest release and tag for $tag." }
Write-Host "Published https://github.com/$repo/releases/tag/$tag"
