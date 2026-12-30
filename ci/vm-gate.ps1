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

# The second session (ci\second-session): only a nightly opens one. Every run
# with the scripts first closes a leftover; a ref without them runs as before.
$laneScript = Join-Path $repo 'ci\second-session\lane.ps1'
$hasLane = Test-Path -LiteralPath $laneScript -PathType Leaf
$warningsFile = Join-Path $artifacts 'second-lane-warnings.txt'
Remove-Item -LiteralPath $warningsFile -Force -ErrorAction SilentlyContinue
$pwshExe = (Get-Process -Id $PID).Path
if (-not $pwshExe -or -not (Test-Path -LiteralPath $pwshExe)) { $pwshExe = Join-Path $PSHOME 'pwsh.exe' }
if (-not (Test-Path -LiteralPath $pwshExe)) { $pwshExe = 'pwsh' }
function Invoke-LaneScript {
    param([string[]]$LaneArgs)
    $out = @(& $pwshExe -NoProfile -NonInteractive -File $laneScript @LaneArgs 2>&1 | ForEach-Object { "$_" })
    return [pscustomobject]@{ Code = $LASTEXITCODE; Output = $out }
}
function Get-LaneReason {
    param([string[]]$Output)
    foreach ($line in $Output) {
        if ($line -match '^\s*one lane:\s*(.+?)\s*$') { return $Matches[1] }
    }
    return $null
}
function Add-LaneWarning {
    param([string]$Text)
    $line = ($Text -replace '\s+', ' ').Trim()
    if (-not $line) { return }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $warningsFile) | Out-Null
    [IO.File]::AppendAllText($warningsFile, $line + "`n", [Text.UTF8Encoding]::new($false))
}
if ($hasLane) {
    try { $null = Invoke-LaneScript @('close') } catch { }
}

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
    if ($Mode -eq 'nightly' -and $hasLane) {
        $openLog = Join-Path $artifacts 'faster-suite\second-lane-open.log'
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $openLog) | Out-Null
        $open = $null
        try { $open = Invoke-LaneScript @('open') }
        catch { $open = [pscustomobject]@{ Code = 1; Output = @("$($_.Exception.Message)") } }
        @($open.Output) | Where-Object { $null -ne $_ } | Out-File -LiteralPath $openLog -Encoding utf8
        if ($open.Code -eq 0) {
            $buildArgs.SecondLane = $true
        }
        else {
            $why = Get-LaneReason $open.Output
            Add-LaneWarning $(if ($why) { "no second session: one lane ($why)" } else { 'no second session: one lane' })
        }
    }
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
    if ($hasLane) { try { $null = Invoke-LaneScript @('close') } catch { } }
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
    # The warnings are run-page commands only through the summary (follow.sh
    # makes every other :: line plain text).
    $warnLines = @()
    foreach ($line in @(Get-Content -LiteralPath $warningsFile -Encoding utf8 -ErrorAction SilentlyContinue)) {
        $clean = ($line -replace '\s+', ' ').Trim() | Hide-Private
        if ($clean) { $warnLines += "::warning::$clean" }
    }
    if ($warnLines.Count -gt 0) {
        Add-Content -LiteralPath $summary -Value $warnLines -Encoding utf8
    }
    $parts = @($log, $summary, $csv, (Join-Path $artifacts 'faster-suite\trx'),
        (Join-Path $artifacts 'faster-suite\second-lane-open.log'),
        (Join-Path $artifacts 'faster-suite\unit-live.console.log'), $env:SSH_KEY_TRACE_DIR, (Join-Path $artifacts 'shots')) |
        Where-Object { Test-Path $_ }
    if ($parts) {
        Compress-Archive -Path $parts -DestinationPath (Join-Path $artifacts "gate-$Id.zip") -Force
    }
}
