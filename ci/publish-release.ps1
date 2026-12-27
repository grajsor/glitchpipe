#!/usr/bin/env pwsh
# publish-release.ps1 - make the Forgejo release for a tag and attach the exe.
#
#   $env:FORGEJO_TOKEN = '<token that may write releases>'
#   .\ci\publish-release.ps1 -Tag 261129.1 -Exe .\Ssh.App.exe
#
# The tag must already be pushed. An existing release is never overwritten:
# delete it in Forgejo first if a tag really has to be published again, and only
# while it is not signed yet. A signed release that must change gets a new number.
# The release's text is the tag's, which must sum up every change since the last
# release (ci/runner/release-notes.sh).
# build.ps1 -Release calls this after a green run; the CI runner does the same
# in ci/runner/gate.sh (it publishes from the container, so the token
# never reaches the build VM).
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Tag,
    [Parameter(Mandatory)][string]$Exe,
    [string]$Server = 'https://scm.safehex.se',
    [string]$Repo = 'bmr/shh'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $env:FORGEJO_TOKEN) { throw 'FORGEJO_TOKEN not set' }
if (-not (Test-Path $Exe -PathType Leaf)) { throw "no exe at $Exe" }

$headers = @{ Authorization = "token $env:FORGEJO_TOKEN"; Accept = 'application/json' }
$api = "$Server/api/v1/repos/$Repo"

# Forgejo would make a missing tag on the default branch's tip: refuse instead.
$tagCheck = Invoke-WebRequest -Uri "$api/tags/$Tag" -Headers $headers -SkipHttpErrorCheck
if ($tagCheck.StatusCode -ne 200) { throw "tag $Tag is not on the server (HTTP $($tagCheck.StatusCode)); push it first" }

$existing = Invoke-WebRequest -Uri "$api/releases/tags/$Tag" -Headers $headers -SkipHttpErrorCheck
if ($existing.StatusCode -eq 200) { throw "release $Tag already exists; not overwriting it" }
if ($existing.StatusCode -ne 404) { throw "could not check for release $Tag (HTTP $($existing.StatusCode))" }

# Git's own bash, not the WSL one a plain "bash" can be.
$bash = Join-Path (git --exec-path) '..\..\..\bin\bash.exe'
$encoding = [Console]::OutputEncoding
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
Push-Location (Split-Path $PSScriptRoot)
try { $text = & $bash ci/runner/release-notes.sh page $Tag } finally { Pop-Location; [Console]::OutputEncoding = $encoding }
if ($LASTEXITCODE -ne 0) { throw "release $Tag has no complete text (TOOLING.md `"To publish a release`")" }

$body = @{ tag_name = $Tag; name = $Tag; body = ($text -join "`n"); draft = $false; prerelease = $false } | ConvertTo-Json
$release = Invoke-RestMethod -Method Post -Uri "$api/releases" -Headers $headers -ContentType 'application/json; charset=utf-8' -Body $body

$hash = (Get-FileHash -LiteralPath $Exe -Algorithm SHA256).Hash.ToLowerInvariant()
# The same exe under both names (PLAN.md Updates), the old one last: with it the release is whole.
foreach ($name in "GlitchPipe-$Tag.exe", "Ssh.App-$Tag.exe") {
    $asset = Invoke-RestMethod -Method Post -Uri "$api/releases/$($release.id)/assets?name=$name" -Headers $headers `
        -Form @{ attachment = Get-Item $Exe }
    # The exe's SHA-256 beside it, in sha256sum's own format (hash, two spaces,
    # name, LF), so a download can be checked.
    $sumFile = Join-Path ([IO.Path]::GetTempPath()) "$name.sha256"
    [IO.File]::WriteAllText($sumFile, "$hash  $name`n", [Text.UTF8Encoding]::new($false))
    try {
        $sum = Invoke-RestMethod -Method Post -Uri "$api/releases/$($release.id)/assets?name=$name.sha256" -Headers $headers `
            -Form @{ attachment = Get-Item -LiteralPath $sumFile }
    } finally {
        Remove-Item -LiteralPath $sumFile -Force -ErrorAction SilentlyContinue
    }
    Write-Host "attached $($asset.name) ($($asset.size) bytes) and $($sum.name)"
}
# What it was built from (ci\build-record.ps1), when that is this exe's. The release goes on without it.
$record = Join-Path (Split-Path $PSScriptRoot) 'artifacts\publish\build.txt'
try {
    if (-not (Test-Path $record) -or -not (Get-Content $record -Raw).Contains($hash)) { throw 'the build left none for this exe' }
    $null = Invoke-RestMethod -Method Post -Uri "$api/releases/$($release.id)/assets?name=GlitchPipe-$Tag.build.txt" -Headers $headers `
        -Form @{ attachment = Get-Item -LiteralPath $record } -TimeoutSec 60
    Write-Host "attached GlitchPipe-$Tag.build.txt"
} catch {
    Write-Warning "$Tag is out without its build record: $($_.Exception.Message)"
}
Write-Host "sign it: tools\release-signing\sign-release.ps1 -Tag $Tag -Sha256 $hash"
Write-Host "released ${Tag}: $($release.html_url)"
