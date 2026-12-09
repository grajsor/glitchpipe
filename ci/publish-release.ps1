#!/usr/bin/env pwsh
# publish-release.ps1 - make the Forgejo release for a tag and attach the exe.
#
#   $env:FORGEJO_TOKEN = '<token that may write releases>'
#   .\ci\publish-release.ps1 -Tag 261129.1 -Exe .\Ssh.App.exe
#
# The tag must already be pushed. An existing release is never overwritten:
# delete it in Forgejo first if a tag really has to be published again.
# build.ps1 -Release calls this after a green run; the CI runner does the same
# two calls in ci/runner/gate.sh (it publishes from the container, so the token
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

$body = @{ tag_name = $Tag; name = $Tag; draft = $false; prerelease = $false } | ConvertTo-Json
$release = Invoke-RestMethod -Method Post -Uri "$api/releases" -Headers $headers -ContentType 'application/json' -Body $body

$name = "Ssh.App-$Tag.exe"
$asset = Invoke-RestMethod -Method Post -Uri "$api/releases/$($release.id)/assets?name=$name" -Headers $headers `
    -Form @{ attachment = Get-Item $Exe }
# The exe's SHA-256 beside it, in sha256sum's own format (hash, two spaces,
# name, LF), so a download can be checked.
$sumFile = Join-Path ([IO.Path]::GetTempPath()) "$name.sha256"
$hash = (Get-FileHash -LiteralPath $Exe -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($sumFile, "$hash  $name`n", [Text.UTF8Encoding]::new($false))
try {
    $sum = Invoke-RestMethod -Method Post -Uri "$api/releases/$($release.id)/assets?name=$name.sha256" -Headers $headers `
        -Form @{ attachment = Get-Item -LiteralPath $sumFile }
} finally {
    Remove-Item -LiteralPath $sumFile -Force -ErrorAction SilentlyContinue
}
Write-Host "released $Tag with $($asset.name) ($($asset.size) bytes) and $($sum.name): $($release.html_url)"
