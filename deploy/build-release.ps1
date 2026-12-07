<#
.SYNOPSIS
  Builds a Abadare Recon Portal release package on the development PC.
.DESCRIPTION
  Runs the tests, publishes the web app in Release mode and zips it, ready to copy to the server.
  The product version comes from Directory.Build.props (VersionPrefix) - see docs/VERSIONING.md. The build stamps the
  version, git commit and build time into the app (shown in the portal footer and at /api/version) and tags the
  commit v<version>. A version already tagged on another commit is refused: bump VersionPrefix first.
  Output: out\AbadareRecon-<yyyyMMdd-HHmm>-v<version>-<git commit>.zip (the app)
          out\AbadareRecon-server-kit-<yyyyMMdd-HHmm>-v<version>-<git commit>.zip (deploy\server scripts)
.EXAMPLE
  cd C:\dev\Abadare-Recon-Portal
  .\deploy\build-release.ps1
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

Write-Host 'Running tests...' -ForegroundColor Cyan
dotnet test --nologo
if ($LASTEXITCODE -ne 0) { throw 'Tests failed. Fix them before building a release.' }

# Version: the one place it is set is Directory.Build.props.
[xml] $props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = @($props.Project.PropertyGroup | ForEach-Object { $_.VersionPrefix } | Where-Object { $_ })[0]
if (-not $version -or $version -notmatch '^\d+\.\d+\.\d+$') { throw "VersionPrefix in Directory.Build.props must look like 1.0.0 (found '$version')." }

$commit = (git rev-parse --short=7 HEAD).Trim()
$head = (git rev-parse HEAD).Trim()
$dirty = git status --porcelain
$revision = $commit
if ($dirty) {
    Write-Warning 'There are uncommitted changes. Commit and push first so the release matches GitHub. This build is marked -dirty and is not tagged.'
    $revision = "$commit-dirty"
}
$tagged = git rev-parse -q --verify "refs/tags/v$version^{commit}" 2>$null
if ($tagged -and $tagged.Trim() -ne $head) {
    throw "Version $version was already released from commit $($tagged.Trim().Substring(0,7)). Bump VersionPrefix in Directory.Build.props (e.g. a patch number) and commit."
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmm'
$builtAt = (Get-Date).ToString('o')
$name = "AbadareRecon-$stamp-v$version-$revision"
$out = Join-Path $root 'out'
$publish = Join-Path $out $name
New-Item -ItemType Directory -Force -Path $out | Out-Null

Write-Host "Publishing Abadare Recon Portal v$version ($revision)..." -ForegroundColor Cyan
dotnet publish src/Abadare.Recon.Web -c Release -o $publish --nologo "-p:SourceRevisionId=$revision" "-p:BuildDate=$builtAt"
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

# Never ship development settings or secrets.
Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $publish 'appsettings.Development.json')
Set-Content -Path (Join-Path $publish 'release.txt') -Value "Abadare Recon Portal v$version`nRelease $name`nBuilt $builtAt from commit $revision"

$zip = "$publish.zip"
Compress-Archive -Path (Join-Path $publish '*') -DestinationPath $zip -Force
Remove-Item -Recurse -Force $publish
# The server scripts travel with every release, so the server always has the matching version.
$kit = Join-Path $out "AbadareRecon-server-kit-$stamp-v$version-$revision.zip"
Compress-Archive -Path (Join-Path $root 'deploy\server\*') -DestinationPath $kit -Force

if (-not $dirty -and -not $tagged) {
    git tag -a "v$version" -m "Abadare Recon Portal $version"
    Write-Host "Tagged v$version. Push the tag: git push origin v$version" -ForegroundColor Yellow
}
Write-Host "Release package ready: $zip" -ForegroundColor Green
Write-Host "Server scripts:        $kit" -ForegroundColor Green
Write-Host 'Copy both to the server: unzip the server kit into C:\AbadareRecon\deploy, put the release zip in C:\AbadareRecon\incoming, then run deploy-release.ps1.'
