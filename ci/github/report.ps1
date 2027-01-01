#!/usr/bin/env pwsh
# report.ps1 - all machines' results in one place, on GitHub. Exit 1 unless
# every test in the list ran and passed: a part that was lost with its machine,
# or that nobody took, leaves tests without a result.
#
# -Folder holds one folder for each machine, with processor.txt, expected.txt
# and results/*.trx.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Folder)

$ErrorActionPreference = 'Stop'
$summary = [Collections.Generic.List[string]]::new()
$problems = [Collections.Generic.List[object]]::new()

# A row of a data test is listed as "Name (values)", or by a text of its own.
function Get-TestName([string]$Text) { $Text.Trim() -replace '^(\w+) ?\(.*$', '$1' }

function Format-Command([string]$Text) { $Text.Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A') }

$expected = @{} # test -> how often the list has it: rows, or two classes with the same name
$ran = @{}      # test -> result file -> how many results; a part that ran twice counts once
$takenBy = @{}  # result file -> machines
$summary.Add('| Machine | Processor | Results | Tests | Not passed |')
$summary.Add('|---|---|---|---|---|')
foreach ($machine in Get-ChildItem $Folder -Directory | Sort-Object { [int]($_.Name -replace '\D') }) {
    $processor = Join-Path $machine.FullName 'processor.txt'
    $list = Join-Path $machine.FullName 'expected.txt'
    if ($expected.Count -eq 0 -and (Test-Path $list)) {
        foreach ($line in Get-Content $list | Where-Object { $_.Trim() }) { $expected[(Get-TestName $line)] += 1 }
    }
    $count = 0; $bad = 0; $files = @()
    foreach ($trx in Get-ChildItem $machine.FullName -Recurse -Filter *.trx | Sort-Object Name) {
        $files += $trx.BaseName
        $takenBy[$trx.BaseName] = @($takenBy[$trx.BaseName]) + $machine.Name | Where-Object { $_ }
        $xml = [xml]::new()
        $xml.Load($trx.FullName)
        # A hang or a crash ends the run: every test after it has no result, so this comes first.
        $ended = @($xml.SelectNodes("//*[local-name()='RunInfo'][@outcome='Error']") | ForEach-Object { $_.InnerText.Trim() })
        if ($ended) {
            $running = foreach ($file in Get-ChildItem $machine.FullName -Recurse -Filter 'Sequence*.xml') {
                ([xml](Get-Content -Raw $file.FullName)).SelectNodes("//*[local-name()='Test'][@Completed='False']") | ForEach-Object { $_.GetAttribute('Name') }
            }
            if ($running) { $ended += "running then: $($running -join ', ')" }
            $problems.Insert(0, [pscustomobject]@{ Test = "$($trx.BaseName) was ended"; Message = $ended -join "`n"; Where = $machine.Name })
        }
        $here = @{}
        foreach ($result in $xml.SelectNodes("//*[local-name()='UnitTestResult']")) {
            $test = Get-TestName $result.GetAttribute('testName')
            $here[$test] += 1
            $count++
            $outcome = $result.GetAttribute('outcome')
            if ($outcome -eq 'Passed') { continue }
            $bad++
            $node = $result.SelectSingleNode(".//*[local-name()='Message']")
            $message = if ($node) { ($node.InnerText.Trim() -split '\r?\n' | Where-Object { $_.Trim() } | Select-Object -First 3) -join "`n" } else { 'no message' }
            if ($outcome -in 'NotExecuted', 'Inconclusive') { $message = "skipped, which no test may be here: $message" }
            $problems.Add([pscustomobject]@{ Test = $test; Message = $message; Where = "$($machine.Name), $($trx.BaseName)" })
        }
        foreach ($test in $here.Keys) {
            if (-not $ran.ContainsKey($test)) { $ran[$test] = @{} }
            $ran[$test][$trx.BaseName] = [Math]::Max([int]$ran[$test][$trx.BaseName], $here[$test])
        }
    }
    $name = if (Test-Path $processor) { (Get-Content -Raw $processor).Trim() } else { 'unknown' }
    $summary.Add("| $($machine.Name) | $name | $(if ($files) { $files -join ', ' } else { 'none' }) | $count | $bad |")
}

foreach ($test in $expected.Keys | Sort-Object) {
    $count = if ($ran.ContainsKey($test)) { ($ran[$test].Values | Measure-Object -Sum).Sum } else { 0 }
    if ($count -lt $expected[$test]) {
        $problems.Add([pscustomobject]@{ Test = $test; Message = "no result: $count of $($expected[$test])"; Where = 'no machine' })
    }
}
if ($expected.Count -eq 0) { $problems.Add([pscustomobject]@{ Test = 'the list of tests'; Message = 'no machine got as far as listing them'; Where = 'no machine' }) }

$summary.Add('')
foreach ($file in $takenBy.Keys | Sort-Object) {
    if ($takenBy[$file].Count -gt 1) { $summary.Add("$file ran twice: $($takenBy[$file] -join ', ')"); $summary.Add('') }
}
$total = "$($expected.Count) tests listed, $($problems.Count) problems; the parts that ran: $(($takenBy.Keys | Sort-Object) -join ', ')"
$summary.Add("**$total**")
foreach ($problem in $problems) {
    $summary.Add('')
    $summary.Add("**$($problem.Test)** ($($problem.Where))")
    $summary.Add('```text'); $summary.Add($problem.Message); $summary.Add('```')
}
$summary | Write-Output
if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content $env:GITHUB_STEP_SUMMARY -Encoding utf8 }
# GitHub shows ten of each kind for a step, and they can be read without a login.
Write-Output "::notice title=count::$total"
foreach ($problem in $problems | Select-Object -First 10) {
    $title = (Format-Command $problem.Test).Replace(':', '%3A').Replace(',', '%2C')
    Write-Output "::error title=${title}::$(Format-Command $problem.Message)"
}
exit [int]($problems.Count -gt 0)
