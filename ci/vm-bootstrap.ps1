#!/usr/bin/env pwsh
# vm-bootstrap.ps1 - the build VM's %USERPROFILE%\gate.ps1, run by the
# Interactive scheduled task shh-gate in the unlocked console session.
#
# It reads %USERPROFILE%\gate-request.json, written by the CI runner:
#   { "id": "<run id>", "ref": "<branch, tag or commit>", "sha": "<the ref's id on the server, or empty>", "version": "<YYMMDD.N or empty>", "mode": "full|build-only|nightly" }
# checks the ref out as it was at that id, and runs that ref's own ci\vm-gate.ps1. Every line of
# artifacts\gate.status starts with the id, so a runner never reads an older
# run's verdict; the last line is "<id> gate done <time> green|failed: <why>".
#
# This copy in the repo is the source: after changing it, copy it to
# %USERPROFILE%\gate.ps1 on the VM, with ci\infra.ps1 and ci\vm-run.ps1
# (installed as run.ps1) beside it (TOOLING.md "CI").
$ErrorActionPreference = 'Stop'
$repo = (Join-Path $env:USERPROFILE 'repos\shh')
# Installed beside this script: the checkout is still the last run's, whatever that was.
. (Join-Path $PSScriptRoot 'infra.ps1')
. (Join-Path $PSScriptRoot 'run.ps1')
Enable-Awake
$fixtureUser = Get-InfraValue 'FIXTURE_USER'
$fixtureHost = Get-InfraValue 'FIXTURE_HOST'
$requestPath = (Join-Path $env:USERPROFILE 'gate-request.json')
$status = Join-Path $repo 'artifacts\gate.status'
New-Item -ItemType Directory -Force (Split-Path $status) | Out-Null

$id = '-'

$outcome = 'failed: unknown'
try {
    if (-not (Test-Path $requestPath)) { throw 'no request' }
    $request = Get-Content $requestPath -Raw | ConvertFrom-Json
    $id = [string]$request.id
    if ($id -notmatch '^[\w.-]+$') { $id = '-'; throw 'bad request id' }
    # What the last run left goes before this one says that it started, or a run
    # that ends before its checkout would show those results as its own.
    foreach ($left in 'gate.log', 'gate-summary.txt', 'test-timings.csv', 'faster-suite', 'key-traces', 'shots') {
        Remove-Item (Join-Path $repo "artifacts\$left") -Recurse -Force -ErrorAction SilentlyContinue
    }

    $round = Assert-NoRound
    @("$id gate started $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')") + @($round | Where-Object { $_ } | ForEach-Object { "$id $_" }) |
        Out-File $status -Encoding utf8

    # A run started by the CI runner asks for a heartbeat (TOOLING.md "CI").
    if ($request.heartbeat -eq $true) { Start-Watchdog 'gate' $id $status $repo $fixtureUser $fixtureHost }

    # $ref and $sha are read here because both are used after the checkout.
    $ref = [string]$request.ref
    $sha = [string]$request.sha
    if (Set-Checkout -Repo $repo -Ref $ref -Sha $sha -Version ([string]$request.version) -StatusFile 'artifacts/gate.status') {
        Write-Status "same commit as the last run: its build is kept"
    }
    Write-Status "commit $(git log --oneline -1)"
    if ($sha) { Write-Status "at $sha" }

    $gate = Join-Path $repo 'ci\vm-gate.ps1'
    if (-not (Test-Path $gate)) { throw "ref '$ref' has no ci\vm-gate.ps1" }
    & $gate -Id $id -Version ([string]$request.version) -Mode ([string]$request.mode)
    $outcome = 'green'
}
catch {
    # One line: the runner reads the verdict from the last line alone.
    $outcome = 'failed: ' + ((($_.Exception.Message -split '\r?\n') | Where-Object { $_.Trim() }) -join ' / ' | Hide-Private)
}
finally {
    Write-Status "gate done $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $outcome"
    Remove-Item $requestPath -ErrorAction SilentlyContinue
}
