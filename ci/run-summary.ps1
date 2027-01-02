#!/usr/bin/env pwsh
# run-summary.ps1 - what a CI run prints at the end, from its log, its status
# lines and its TRX files. Used by ci\vm-gate.ps1 and ci\vm-focus.ps1 on the
# build VM. The summary file holds Forgejo workflow commands (::group::), so
# the runner prints it as folded sections:
#   - the result lines of each dotnet test run, then every failed test with its
#     message, and each skipped one with its reason (not folded: a failure
#     should be seen without a click);
#   - the phase table, beside the last green run's when -Baseline names one;
#   - the slowest tests and the time per test class.
# -Csv writes every test: suite, class, test, outcome and seconds.
# -SaveBaseline (a green full gate only) keeps this run's phases as the next
# run's comparison.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Id,
    [Parameter(Mandatory)][string]$Log,
    [Parameter(Mandatory)][string]$Status,
    [Parameter(Mandatory)][string]$TrxDir,
    [Parameter(Mandatory)][string]$Summary,
    [Parameter(Mandatory)][string]$Csv,
    [string]$Baseline,
    [switch]$SaveBaseline,
    [string]$Label,
    [double]$Seconds
)

$ErrorActionPreference = 'Stop'
$inv = [Globalization.CultureInfo]::InvariantCulture
$lines = [System.Collections.Generic.List[string]]::new()
function Add([string]$Text) { $lines.Add($Text) }
function Format-Seconds([double]$Value) { [string]::Format($inv, '{0,8:0.0} s', $Value) }

# --- the tests, from every TRX file under TrxDir -----------------------------
$tests = [System.Collections.Generic.List[object]]::new()
Get-ChildItem $TrxDir -Filter *.trx -Recurse -ErrorAction SilentlyContinue | ForEach-Object {
    $suite = $_.Directory.Name
    $trx = [xml](Get-Content $_.FullName -Raw)
    $classes = @{}
    foreach ($definition in @($trx.TestRun.TestDefinitions.UnitTest)) {
        if ($definition) { $classes[[string]$definition.id] = [string]$definition.TestMethod.className }
    }
    foreach ($result in @($trx.TestRun.Results.UnitTestResult)) {
        if (-not $result) { continue }
        $class = [string]$classes[[string]$result.testId]
        $short = if ($class) { ($class -split '\.')[-1] } else { '?' }
        $span = [TimeSpan]::Zero
        # Not $seconds: PowerShell names ignore case, and -Seconds is a parameter.
        $testSeconds = if ([TimeSpan]::TryParse([string]$result.duration, $inv, [ref]$span)) { $span.TotalSeconds } else { 0 }
        $tests.Add([pscustomobject]@{
            Suite = $suite
            Class = $short
            Test = [string]$result.testName
            Outcome = [string]$result.outcome
            Seconds = $testSeconds
            Message = [string]$result.Output.ErrorInfo.Message
        })
    }
}

# Windows PowerShell writes a #TYPE line without -NoTypeInformation; PowerShell 7 warns with it.
$csvArgs = if ($PSVersionTable.PSVersion.Major -lt 6) { @{ NoTypeInformation = $true } } else { @{} }
$tests | Sort-Object Suite, Class, Test |
    Select-Object Suite, Class, Test, Outcome, @{ n = 'Seconds'; e = { [string]::Format($inv, '{0:0.000}', $_.Seconds) } } |
    Export-Csv $Csv -Encoding utf8 @csvArgs

# --- results and failures -----------------------------------------------------
Add '::group::results'
$text = if (Test-Path $Log) { @(Get-Content $Log) } else { @() }
# dotnet test's own summary: "Passed!  - Failed: 0, ..." at the default detail,
# "Test Run Successful." with "Total tests: 3" and the counts at CI's (normal).
$text | Where-Object { $_ -match '^(Passed|Failed)!|^Test Run (Successful|Failed|Aborted)|^\s*(Total tests|Passed|Failed|Skipped|Total time):|^\s*\[(ok|update|unknown)\]' } |
    ForEach-Object { Add $_.Trim() }
foreach ($group in $tests | Group-Object Suite | Sort-Object Name) {
    $counts = $group.Group | Group-Object Outcome | ForEach-Object { "$($_.Name.ToLowerInvariant()) $($_.Count)" }
    $sum = ($group.Group | Measure-Object Seconds -Sum).Sum
    Add ([string]::Format($inv, '{0,-16} {1} · {2:0} s of test time', $group.Name, ($counts -join ', '), $sum))
}
Add '::endgroup::'

$failed = @($tests | Where-Object Outcome -eq 'Failed')
foreach ($test in $failed) {
    Add ''
    Add ([string]::Format($inv, 'FAILED {0} ({1}, {2:0.0} s)', $test.Test, $test.Suite, $test.Seconds))
    $test.Message -split '\r?\n' | Select-Object -First 15 | ForEach-Object { Add "    $_" }
}
if ($failed) { Add '' }

# A skipped test (Inconclusive is NotExecuted in a TRX) leaves the run green.
# The benchmarks always skip here.
$skipped = @($tests | Where-Object { $_.Outcome -eq 'NotExecuted' -and $_.Message -notmatch 'SSH_BENCH=1' })
foreach ($test in $skipped) {
    Add "skipped $($test.Test) ($($test.Suite)): $(($test.Message -split '\r?\n')[0])"
}
if ($skipped) { Add '' }

# --- phases -------------------------------------------------------------------
$phases = [System.Collections.Generic.List[object]]::new()
if (Test-Path $Status) {
    foreach ($line in Get-Content $Status) {
        if ($line -match "^$([regex]::Escape($Id)) phase (done|failed) ([0-9.]+) (.+)$") {
            $phases.Add([pscustomobject]@{ Name = $Matches[3]; Seconds = [double]::Parse($Matches[2], $inv); Failed = $Matches[1] -eq 'failed' })
        }
    }
}

$before = $null
if ($Baseline -and (Test-Path $Baseline)) {
    try { $before = Get-Content $Baseline -Raw | ConvertFrom-Json } catch { $before = $null }
}

if ($phases.Count -gt 0) {
    $title = if ($before) { "phases (beside the last green full gate: $($before.label), $($before.date))" } else { 'phases' }
    Add "::group::$title"
    foreach ($phase in $phases) {
        $row = [string]::Format($inv, '  {0,-16}{1}', $phase.Name, (Format-Seconds $phase.Seconds))
        if ($phase.Failed) { $row += '  failed' }
        if ($before) {
            $old = @($before.phases | Where-Object name -eq $phase.Name) | Select-Object -First 1
            if ($old) {
                $row += [string]::Format($inv, '   was {0}  {1:+0.0;-0.0;0.0} s', (Format-Seconds ([double]$old.seconds)).Trim(), $phase.Seconds - [double]$old.seconds)
            }
        }
        Add $row
    }
    if ($Seconds -gt 0) {
        $row = [string]::Format($inv, '  {0,-16}{1}', 'total', (Format-Seconds $Seconds))
        if ($before -and $before.total) {
            $row += [string]::Format($inv, '   was {0}  {1:+0.0;-0.0;0.0} s', (Format-Seconds ([double]$before.total)).Trim(), $Seconds - [double]$before.total)
        }
        Add $row
    }
    Add '::endgroup::'
}
else {
    # A ref whose build.ps1 does not report phases: its own table from the log.
    $start = [Array]::FindLastIndex([string[]]$text, [Predicate[string]] { param($l) $l -match '^phase timings:' })
    if ($start -ge 0) {
        Add '::group::phases'
        $text[$start..($text.Count - 1)] | ForEach-Object { Add "  $_" }
        Add '::endgroup::'
    }
}

# --- where the test time went -------------------------------------------------
if ($tests.Count -gt 0) {
    Add '::group::slowest 25 tests'
    foreach ($test in $tests | Sort-Object Seconds -Descending | Select-Object -First 25) {
        Add ([string]::Format($inv, '{0}  {1,-14} {2}.{3}', (Format-Seconds $test.Seconds), $test.Suite, $test.Class, $test.Test))
    }
    Add '::endgroup::'

    Add '::group::time per test class'
    foreach ($group in $tests | Group-Object Suite, Class | ForEach-Object {
            [pscustomobject]@{ Name = $_.Name -replace ', ', ' · '; Count = $_.Count; Seconds = ($_.Group | Measure-Object Seconds -Sum).Sum }
        } | Sort-Object Seconds -Descending) {
        Add ([string]::Format($inv, '{0}  {1,4} tests  {2}', (Format-Seconds $group.Seconds), $group.Count, $group.Name))
    }
    Add '::endgroup::'
}

$lines | Out-File $Summary -Encoding utf8

if ($SaveBaseline -and $Baseline -and $phases.Count -gt 0) {
    [pscustomobject]@{
        label = $Label
        date = (Get-Date -Format 'yyyy-MM-dd HH:mm')
        total = $Seconds
        phases = @($phases | ForEach-Object { [pscustomobject]@{ name = $_.Name; seconds = $_.Seconds } })
    } | ConvertTo-Json -Depth 4 | Set-Content $Baseline -Encoding utf8
}
