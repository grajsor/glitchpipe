#!/usr/bin/env pwsh
# vm-focus.ps1 - the build VM's %USERPROFILE%\focus.ps1, run by the Interactive
# scheduled task shh-focus in the unlocked console session (like shh-gate).
# A focused run: only the tests a filter names, never the full gate.
#
# It reads %USERPROFILE%\focus-request.json, written by ci\focus.ps1:
#   { "id": "<run id>", "ref": "<branch or commit>", "filter": "<dotnet test filter>", "catalogue": true|false, "windowsRdp": true|false }
# checks the ref out and runs .\build.ps1 -Acceptance -Only <filter> against the
# fixture container. With "catalogue", Catalogue.Screens is added to the filter
# and its PNGs land in artifacts\focus\catalogue. Every status line starts with
# the id; the last is "<id> focus done <time> green|failed: <why>", and
# artifacts\focus-<id>.zip holds the log, the TRX files and the catalogue.
#
# This copy in the repo is the source: after changing it, copy it to
# %USERPROFILE%\focus.ps1 on the VM, with ci\infra.ps1 and ci\vm-run.ps1
# (installed as run.ps1) beside it, with ci\focus.ps1 -Install
# (TOOLING.md "Focused runs on the build VM").
$ErrorActionPreference = 'Stop'
$repo = (Join-Path $env:USERPROFILE 'repos\shh')
# Installed beside this script: the checkout is still the last run's, whatever that was.
. (Join-Path $PSScriptRoot 'infra.ps1')
. (Join-Path $PSScriptRoot 'run.ps1')
Enable-Awake
$fixtureUser = Get-InfraValue 'FIXTURE_USER'
$fixtureHost = Get-InfraValue 'FIXTURE_HOST'
$requestPath = (Join-Path $env:USERPROFILE 'focus-request.json')
$status = Join-Path $repo 'artifacts\focus.status'
New-Item -ItemType Directory -Force (Split-Path $status) | Out-Null

$id = '-'

$outcome = 'failed: unknown'
$out = Join-Path $repo 'artifacts\focus'
$watch = [System.Diagnostics.Stopwatch]::StartNew()
try {
    if (-not (Test-Path $requestPath)) { throw 'no request' }
    $request = Get-Content $requestPath -Raw | ConvertFrom-Json
    $id = [string]$request.id
    if ($id -notmatch '^[\w.-]+$') { $id = '-'; throw 'bad request id' }
    # What the last run left goes before this one says that it started, or a run
    # that ends before its checkout would show those results as its own.
    Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
    $round = Assert-NoRound
    @("$id focus started $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')") + @($round | Where-Object { $_ } | ForEach-Object { "$id $_" }) |
        Out-File $status -Encoding utf8

    # A run started by the CI runner asks for a heartbeat (TOOLING.md "CI");
    # ci\focus.ps1 runs ask for none.
    if ($request.heartbeat -eq $true) { Start-Watchdog 'focus' $id $status $repo $fixtureUser $fixtureHost }

    $ref = [string]$request.ref
    # No id or version: origin's tip first, then the ref itself.
    $null = Set-Checkout -Repo $repo -Ref $ref -Sha '' -Version '' -StatusFile 'artifacts/focus.status'
    Write-Status "commit $(git log --oneline -1)"

    $filter = [string]$request.filter
    if (-not $filter) { throw 'no filter' }
    New-Item -ItemType Directory -Force $out | Out-Null
    $env:SSH_FIXTURE_REMOTE = "$fixtureUser@$fixtureHost"
    $env:SSH_TRX = Join-Path $out 'trx'
    # Each test app's key trace (and the traces beside it) outlives its test
    # directory and goes into the run's zip, as in the gate.
    $env:SSH_KEY_TRACE_DIR = Join-Path $out 'key-traces'
    if ($request.catalogue) {
        $env:SSH_CATALOGUE_OUT = Join-Path $out 'catalogue'
        $filter = "($filter)|FullyQualifiedName~Ssh.Tests.Catalogue."
    }

    # Phase lines in the status file and one log line per test (TOOLING.md "CI").
    $env:SSH_PHASE_STATUS = $status
    $env:SSH_PHASE_ID = $id
    $env:SSH_TEST_VERBOSE = '1'

    # The real-Windows RDP tests only when the run asks for them
    # (windows_rdp); otherwise build.ps1 forgets the host and they skip.
    $buildArgs = @{ Acceptance = $true; Only = $filter; NoUpdateCheck = $true }
    if ($request.PSObject.Properties['windowsRdp'] -and $request.windowsRdp) { $buildArgs.WindowsRdp = $true }
    # Only a ref whose build.ps1 knows the switch (it also wrote the marker).
    if ((Get-Command (Join-Path $repo 'build.ps1')).Parameters.ContainsKey('ReuseBuild')) { $buildArgs.ReuseBuild = $true }

    # A VM with VBS running is 3.5 times slower (the ref's own check, where it
    # has one).
    $vbsCheck = Join-Path $repo 'ci\assert-no-vbs.ps1'
    if (Test-Path $vbsCheck) { & $vbsCheck }

    $global:LASTEXITCODE = 0
    & (Join-Path $repo 'build.ps1') @buildArgs *>&1 | Hide-Private |
        Tee-Object (Join-Path $out 'focus.log')
    if ($LASTEXITCODE -ne 0) { throw "build.ps1 exited with $LASTEXITCODE" }

    # A run of zero tests is not a green run (vetting K-4): build.ps1 checks
    # the filter's list, this checks what actually ran. Each run's TRX is in
    # trx\<label>\<label>.trx, and a TRX with no results counts 0 (an XPath
    # count, never @($null).Count, which is 1).
    $executed = 0
    foreach ($file in @(Get-ChildItem (Join-Path $out 'trx') -Filter *.trx -Recurse -ErrorAction SilentlyContinue)) {
        [xml]$trx = Get-Content $file.FullName -Raw
        $executed += $trx.SelectNodes('//*[local-name()="UnitTestResult"]').Count
    }

    if ($executed -eq 0) { throw 'the filter executed no test' }
    $outcome = 'green'
}
catch {
    $outcome = 'failed: ' + ((($_.Exception.Message -split '\r?\n') | Where-Object { $_.Trim() }) -join ' / ' | Hide-Private)
}
finally {
    $watch.Stop()
    Hide-PrivateFile (Join-Path $out 'trx'), (Join-Path $out 'key-traces')
    # The ref's own ci\run-summary.ps1, where it has one: what the runner prints.
    $summaryScript = Join-Path $repo 'ci\run-summary.ps1'
    if ((Test-Path $out) -and (Test-Path $summaryScript)) {
        try {
            & $summaryScript -Id $id -Log (Join-Path $out 'focus.log') -Status $status -TrxDir (Join-Path $out 'trx') `
                -Summary (Join-Path $out 'focus-summary.txt') -Csv (Join-Path $out 'test-timings.csv') `
                -Seconds $watch.Elapsed.TotalSeconds
        }
        catch {
            "the summary failed: $($_.Exception.Message)" | Out-File (Join-Path $out 'focus-summary.txt') -Encoding utf8
        }
    }
    if (Test-Path $out) {
        Compress-Archive -Path (Join-Path $out '*') -DestinationPath (Join-Path $repo "artifacts\focus-$id.zip") -Force
    }
    Write-Status "focus done $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $outcome"
    Remove-Item $requestPath -ErrorAction SilentlyContinue
}
