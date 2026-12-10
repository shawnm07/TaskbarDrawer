# Puts a published release on winget: fills in the manifest in winget\ and, with -Submit, opens the pull request that adds
# it to https://github.com/microsoft/winget-pkgs. The release workflow runs this; it can also be run by hand.
#   .\winget-submit.ps1 -Tag v1.2.3            only writes the manifest, to dist\winget
#   .\winget-submit.ps1 -Tag v1.2.3 -Submit    also submits it, as whoever gh is signed in as (GH_TOKEN, or gh auth login)
param([Parameter(Mandatory)][string]$Tag, [switch]$Submit)
$ErrorActionPreference = 'Stop'

$id       = 'shawnm07.TaskbarDrawer'
$repo     = 'shawnm07/TaskbarDrawer'
$upstream = 'microsoft/winget-pkgs'
$folder   = 'manifests/s/shawnm07/TaskbarDrawer'

# gh's answer, or an error with what it said. With -OrNull, "not found" isn't an error.
function Invoke-GitHub([string]$Path, $Body, [switch]$OrNull) {
    $ErrorActionPreference = 'Continue' # gh's messages aren't PowerShell errors
    $ghArgs = @('api', $Path)
    $file = $null
    if ($Body) {
        $file = [IO.Path]::GetTempFileName()
        [IO.File]::WriteAllText($file, (ConvertTo-Json $Body -Depth 8)) # without the byte order mark that piping adds
        $ghArgs += '-X', 'POST', '--input', $file
    }
    $said = & gh @ghArgs 2>&1
    $code = $LASTEXITCODE
    $global:LASTEXITCODE = 0 # errors are thrown from here on; left as it was, it would fail the workflow when nothing's wrong
    if ($file) { Remove-Item $file }
    if ($code -eq 0) { return ($said | Where-Object { $_ -isnot [Management.Automation.ErrorRecord] }) -join "`n" | ConvertFrom-Json }
    $why = ($said | ForEach-Object { "$_" }) -join ' '
    if ($OrNull -and $why -match 'HTTP 404') { return $null }
    throw "GitHub: $why"
}

function Stop-Here([string]$Why) {
    if ($env:GITHUB_ACTIONS) { Write-Host "::warning::$Why" } else { Write-Warning $Why }
}

# ---- the manifest

if ($Tag -notmatch '^v(\d+\.\d+\.\d+)$') { Stop-Here "$Tag isn't a normal release, so it doesn't go on winget."; return }
$version = $Matches[1]

$release = Invoke-GitHub "repos/$repo/releases/tags/$Tag"
$asset = $release.assets | Where-Object { $_.name -eq 'TaskbarDrawer.exe' }
if (-not $asset -or $asset.digest -notmatch '^sha256:([0-9a-f]{64})$') { throw "Release $Tag has no TaskbarDrawer.exe with a hash" }
$sha256 = $Matches[1].ToUpperInvariant()
$date = ([datetime]$release.published_at).ToUniversalTime().ToString('yyyy-MM-dd')

$out = Join-Path $PSScriptRoot "dist\winget\$folder\$version"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $out | Out-Null
$files = foreach ($t in Get-ChildItem (Join-Path $PSScriptRoot 'winget') -Filter *.yaml) {
    $text = [IO.File]::ReadAllText($t.FullName).Replace("`r`n", "`n").Replace('{VERSION}', $version).Replace('{SHA256}', $sha256).Replace('{DATE}', $date)
    [IO.File]::WriteAllText((Join-Path $out $t.Name), $text)
    @{ path = "$folder/$version/$($t.Name)"; mode = '100644'; type = 'blob'; content = $text }
}
Write-Host "Wrote $out"

$validated = $false
if (Get-Command winget -ErrorAction SilentlyContinue) {
    $said = winget validate --manifest $out --disable-interactivity
    $code = $LASTEXITCODE
    $global:LASTEXITCODE = 0
    $said | Write-Host
    # Warnings have an exit code of their own, and which ones there are depends on how new this winget is.
    if ($code -ne 0 -and -not ($said -match 'succeeded with warnings')) { throw "winget says the manifest is wrong ($code)" }
    $validated = $true
}
if (-not $Submit) { return }

# ---- the pull request

if (-not (Invoke-GitHub "repos/$upstream/contents/$folder" -OrNull)) {
    Stop-Here "$id isn't on winget yet. Once its first version has been accepted there, run this again for $Tag."
    return
}
if (Invoke-GitHub "repos/$upstream/contents/$folder/$version" -OrNull) { Write-Host "$id $version is already on winget."; return }

$me = Invoke-GitHub 'user'
$open = (Invoke-GitHub ("search/issues?q=" + [uri]::EscapeDataString("repo:$upstream is:pr is:open author:$($me.login) in:title $id $version"))).items
if ($open) { Write-Host "Already submitted: $($open[0].html_url)"; return }

$fork = "$($me.login)/winget-pkgs"
if (-not (Invoke-GitHub "repos/$fork" -OrNull)) { throw "$fork doesn't exist. Fork https://github.com/$upstream first." }

# Built on the fork as it is. It's usually well behind, which doesn't matter for files that are new, and bringing it up to
# date would take a token that's allowed to change workflows.
$base = (Invoke-GitHub "repos/$fork/git/ref/heads/master").object.sha
$title = "Update: $id to $version"
$branch = "$id-$version-$((Get-Date).ToUniversalTime().ToString('yyyyMMddHHmmss'))"
$who = @{ name = $me.login; email = "$($me.id)+$($me.login)@users.noreply.github.com" }
$tree = Invoke-GitHub "repos/$fork/git/trees" @{ base_tree = (Invoke-GitHub "repos/$fork/git/commits/$base").tree.sha; tree = @($files) }
$commit = Invoke-GitHub "repos/$fork/git/commits" @{ message = $title; tree = $tree.sha; parents = @($base); author = $who; committer = $who }
Invoke-GitHub "repos/$fork/git/refs" @{ ref = "refs/heads/$branch"; sha = $commit.sha } | Out-Null

$checked = if ($validated) { 'x' } else { ' ' }
$body = @"
## Description

Updates **$id** to version **$version**. [Release notes](https://github.com/$repo/releases/tag/$Tag)

Submitted by the release workflow of [TaskbarDrawer](https://github.com/$repo).

## Checklist

- [x] Signed the [Contributor License Agreement](https://cla.opensource.microsoft.com)

## Manifest Checklist

- [x] Checked that there aren't other open [pull requests](https://github.com/$upstream/pulls) for the same manifest update/change
- [x] This PR only modifies one (1) manifest
- [$checked] Validated manifest locally with ``winget validate --manifest <path>``
- [ ] Tested manifest locally with ``winget install --manifest <path>``
- [x] Manifest conforms to the [1.28 schema](https://github.com/$upstream/tree/master/doc/manifest/schema/1.28.0)
"@.Replace("`r`n", "`n")
$pull = Invoke-GitHub "repos/$upstream/pulls" @{ title = $title; head = "$($me.login):$branch"; base = 'master'; body = $body }
Write-Host "Submitted: $($pull.html_url)"
