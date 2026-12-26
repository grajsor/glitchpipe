#!/usr/bin/env pwsh
# vm-gate.ps1 - the gate as the build VM runs it, started by vm-bootstrap.ps1
# in the console session. It throws when the build or a test fails, and always
# leaves artifacts\gate-<id>.zip (log, TRX files, key traces, screenshots).
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Id,
    [string]$Version,
    # nightly = full plus the dormant real-Windows RDP tests (-WindowsRdp).
    [ValidateSet('full', 'build-only', 'nightly', '')][string]$Mode = 'full'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'infra.ps1')
$fixtureUser = Get-InfraValue 'FIXTURE_USER'
$fixtureHost = Get-InfraValue 'FIXTURE_HOST'
$repo = Split-Path $PSScriptRoot
Set-Location $repo
$artifacts = Join-Path $repo 'artifacts'
$log = Join-Path $artifacts 'gate.log'

$env:SSH_FIXTURE_REMOTE = "$fixtureUser@$fixtureHost"
$env:SSH_TRX = '1'
$env:SSH_KEY_TRACE_DIR = Join-Path $artifacts 'key-traces'
New-Item -ItemType Directory -Force $env:SSH_KEY_TRACE_DIR | Out-Null
# The runner shows the run as stages from build.ps1's phase lines in the status
# file, and each test's line from the log as it finishes (TOOLING.md "CI").
$status = Join-Path $artifacts 'gate.status'
$env:SSH_PHASE_STATUS = $status
$env:SSH_PHASE_ID = $Id
$env:SSH_TEST_VERBOSE = '1'
# The last green full gate's phases, beside which the next run's are printed.
$baseline = (Join-Path $env:USERPROFILE 'gate-last-green.json')
$watch = [System.Diagnostics.Stopwatch]::StartNew()
$green = $false

# A release (a tag) runs the Release tests; the nightly and a gate by hand run everything.
$release = $Mode -eq 'full' -and $Version
$buildArgs = if ($Mode -eq 'build-only') { @{ NoTest = $true } } elseif ($release) { @{ Acceptance = $true } } else { @{ Acceptance = $true; Full = $true } }
if ($Mode -eq 'nightly') { $buildArgs.WindowsRdp = $true; $buildArgs.ClearForeground = $true }
if ($Version) { $buildArgs.Version = $Version }
# The same commit built by the run before (a focus run, or a gate): build.ps1
# checks that itself and builds as usual otherwise. A release never reuses.
if (-not $Version -and $Mode -ne 'build-only') { $buildArgs.ReuseBuild = $true }

# The foreground logger (%USERPROFILE%\fg.ps1, if present) records which window
# had the focus, for a test that lost it.
$fgScript = (Join-Path $env:USERPROFILE 'fg.ps1')
$fg = if (Test-Path $fgScript) { Start-Job -FilePath $fgScript } else { $null }
try {
    # A VM with VBS running is 3.5 times slower: the run would time out and
    # measure the VM, not the app.
    if ($Mode -ne 'build-only') { & (Join-Path $repo 'ci\assert-no-vbs.ps1') }
    $global:LASTEXITCODE = 0
    & (Join-Path $repo 'build.ps1') @buildArgs *>&1 | Hide-Private | Tee-Object $log
    if ($LASTEXITCODE -ne 0) { throw "build.ps1 exited with $LASTEXITCODE" }
    $green = $true
}
catch {
    "$($_.Exception.Message)" | Hide-Private | Out-File $log -Append -Encoding utf8
    throw
}
finally {
    if ($fg) { Stop-Job $fg; Remove-Job $fg -Force }
    $watch.Stop()
    # gate-summary.txt is what the CI run prints (ci\run-summary.ps1): the
    # results, each failed test with its message, the phases beside the last
    # green full gate's, the slowest tests and the time per test class.
    $summary = Join-Path $artifacts 'gate-summary.txt'
    $csv = Join-Path $artifacts 'test-timings.csv'
    Hide-PrivateFile (Join-Path $artifacts 'faster-suite'), $env:SSH_KEY_TRACE_DIR
    try {
        & (Join-Path $repo 'ci\run-summary.ps1') -Id $Id -Log $log -Status $status `
            -TrxDir (Join-Path $artifacts 'faster-suite\trx') -Summary $summary -Csv $csv `
            -Baseline $baseline -SaveBaseline:($green -and $Mode -ne 'build-only' -and -not $release) `
            -Label "$(git log --oneline -1 --no-decorate)" -Seconds $watch.Elapsed.TotalSeconds
    }
    catch {
        "the summary failed: $($_.Exception.Message)" | Out-File $summary -Encoding utf8
    }
    # Once a night: this machine's own copies against the ref's. Nothing else
    # says that a changed script was never installed.
    if ($Mode -eq 'nightly') {
        foreach ($pair in @(@('vm-bootstrap.ps1', 'gate.ps1'), @('vm-focus.ps1', 'focus.ps1'), @('infra.ps1', 'infra.ps1'))) {
            $installed = Join-Path $env:USERPROFILE $pair[1]
            if (-not (Test-Path $installed) -or (Get-FileHash $installed).Hash -ne (Get-FileHash (Join-Path $PSScriptRoot $pair[0])).Hash) {
                "::warning::the build machine's $($pair[1]) is not this ref's ci\$($pair[0]): .\ci\focus.ps1 -Install" |
                    Out-File $summary -Append -Encoding utf8
            }
        }
    }
    $parts = @($log, $summary, $csv, (Join-Path $artifacts 'faster-suite\trx'),
        (Join-Path $artifacts 'faster-suite\unit-live.console.log'), $env:SSH_KEY_TRACE_DIR, (Join-Path $artifacts 'shots')) |
        Where-Object { Test-Path $_ }
    if ($parts) {
        Compress-Archive -Path $parts -DestinationPath (Join-Path $artifacts "gate-$Id.zip") -Force
    }
}
