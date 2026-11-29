#!/usr/bin/env pwsh
# vm-gate.ps1 - the gate as the build VM runs it, started by vm-bootstrap.ps1
# in the console session. It throws when the build or a test fails, and always
# leaves artifacts\gate-<id>.zip (log, TRX files, key traces, screenshots).
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Id,
    [string]$Version,
    [ValidateSet('full', 'build-only', '')][string]$Mode = 'full'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
Set-Location $repo
$artifacts = Join-Path $repo 'artifacts'
$log = Join-Path $artifacts 'gate.log'

$env:SSH_FIXTURE_REMOTE = 'root@FIXTURE_HOST'
$env:SSH_TRX = '1'
$env:SSH_KEY_TRACE_DIR = Join-Path $artifacts 'key-traces'
New-Item -ItemType Directory -Force $env:SSH_KEY_TRACE_DIR | Out-Null

$buildArgs = if ($Mode -eq 'build-only') { @{ NoTest = $true } } else { @{ Acceptance = $true; Full = $true } }
if ($Version) { $buildArgs.Version = $Version }

# The foreground logger (C:\Users\test\fg.ps1, if present) records which window
# had the focus, for a test that lost it.
$fgScript = 'C:\Users\test\fg.ps1'
$fg = if (Test-Path $fgScript) { Start-Job -FilePath $fgScript } else { $null }
try {
    $global:LASTEXITCODE = 0
    & (Join-Path $repo 'build.ps1') @buildArgs *>&1 | Tee-Object $log
    if ($LASTEXITCODE -ne 0) { throw "build.ps1 exited with $LASTEXITCODE" }
}
catch {
    "$($_.Exception.Message)" | Out-File $log -Append -Encoding utf8
    throw
}
finally {
    if ($fg) { Stop-Job $fg; Remove-Job $fg -Force }
    # gate-summary.txt is what the CI run prints: the result lines, each failed
    # test with its message, and the phase table.
    $summary = Join-Path $artifacts 'gate-summary.txt'
    $lines = [System.Collections.Generic.List[string]]::new()
    if (Test-Path $log) {
        $text = Get-Content $log
        $text | Where-Object { $_ -match '^(Passed|Failed)!|^\s*\[(ok|update)\]' } | ForEach-Object { $lines.Add($_.Trim()) }
        Get-ChildItem (Join-Path $artifacts 'faster-suite\trx') -Filter *.trx -Recurse -ErrorAction SilentlyContinue | ForEach-Object {
            $trx = [xml](Get-Content $_.FullName -Raw)
            foreach ($r in @($trx.TestRun.Results.UnitTestResult | Where-Object { $_.outcome -eq 'Failed' })) {
                $lines.Add('')
                $lines.Add("FAILED $($r.testName) ($($r.duration))")
                $message = [string]$r.Output.ErrorInfo.Message
                $message -split '\r?\n' | Select-Object -First 15 | ForEach-Object { $lines.Add("    $_") }
            }
        }
        $start = [Array]::FindLastIndex([string[]]$text, [Predicate[string]] { param($l) $l -match '^phase timings:' })
        if ($start -ge 0) { $lines.Add(''); $text[$start..($text.Count - 1)] | ForEach-Object { $lines.Add($_) } }
    }
    $lines | Out-File $summary -Encoding utf8
    $parts = @($log, $summary,(Join-Path $artifacts 'faster-suite\trx'), $env:SSH_KEY_TRACE_DIR, (Join-Path $artifacts 'shots')) |
        Where-Object { Test-Path $_ }
    if ($parts) {
        Compress-Archive -Path $parts -DestinationPath (Join-Path $artifacts "gate-$Id.zip") -Force
    }
}
