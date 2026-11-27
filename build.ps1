#!/usr/bin/env pwsh
# build.ps1 - test, publish, and put Ssh.App.exe in this folder.
#
#   .\build.ps1              # dotnet test (live tests need the WSL fixture), then publish
#   .\build.ps1 -NoTest      # publish only
#   .\build.ps1 -NoUpdateCheck     # skip the dependency report at the end
#   .\build.ps1 -Acceptance        # then the 53 non-Regression UI acceptance tests (opens windows)
#   .\build.ps1 -Acceptance -Full  # all 67, with the 14 long-running core tests
#
# The exe is self-contained single-file win-x64 (see TOOLING.md "Publish" for why
# IncludeAllContentForSelfExtract is required on .NET 11 WPF).
param(
    [switch]$NoTest,
    [switch]$Acceptance,
    [switch]$Full,
    [switch]$NoUpdateCheck
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

# Phase timings, printed at the end. SSH_TRX=1 writes the two dotnet test runs'
# TRX files to artifacts\faster-suite\trx; SSH_TRX=<dir> writes them under <dir>.
$timings = [System.Collections.Generic.List[object]]::new()
$total = [System.Diagnostics.Stopwatch]::StartNew()
$script:target = $null
$script:updateJob = $null

function Invoke-Phase {
    param([string]$Name, [scriptblock]$Body)
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    try { & $Body }
    finally {
        $watch.Stop()
        $timings.Add([pscustomobject]@{ Phase = $Name; Seconds = $watch.Elapsed.TotalSeconds })
    }
}

function Get-TrxArgs {
    param([string]$Label)
    if (-not $env:SSH_TRX) { return @() }
    $dir = if ($env:SSH_TRX -eq '1') { Join-Path $PSScriptRoot 'artifacts\faster-suite\trx' } else { $env:SSH_TRX }
    $runDir = Join-Path $dir $Label
    New-Item -ItemType Directory -Force -Path $runDir | Out-Null
    return @('--results-directory', $runDir, '--logger', "trx;LogFileName=$Label.trx")
}

try {
Invoke-Phase 'ssh.net' {
    # SSH.NET with the Kerberos patch, built once into external/sshnet/packages.
    & (Join-Path $PSScriptRoot 'external\sshnet\build.ps1')
}

if (-not $NoTest) {
    Invoke-Phase 'unit/live' {
        # Acceptance tests run after publishing, against the exe that ships.
        Remove-Item Env:SSH_ACCEPTANCE -ErrorAction SilentlyContinue
        $trx = @(Get-TrxArgs 'unit-live')
        dotnet test ssh.slnx -c Release @trx
        if ($LASTEXITCODE -ne 0) { throw "dotnet test failed ($LASTEXITCODE)" }
    }
}

Invoke-Phase 'publish' {
    $publish = Join-Path $PSScriptRoot 'artifacts\publish'
    dotnet publish src\Ssh.App\Ssh.App.csproj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true `
        -p:DebugType=None -p:DebugSymbols=false -o $publish
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

    $exes = @(Get-ChildItem $publish -Filter *.exe)
    if ($exes.Count -ne 1) { throw "expected exactly one exe in $publish, found $($exes.Count)" }

    $script:target = Join-Path $PSScriptRoot 'Ssh.App.exe'
    Copy-Item $exes[0].FullName $script:target -Force
    # A Low-integrity label (sandboxed checkout) stops the single-file bundle from
    # extracting to %TEMP%; see TOOLING.md.
    icacls $script:target /setintegritylevel Medium | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls could not set Medium integrity on $script:target ($LASTEXITCODE)" }

    $size = (Get-Item $script:target).Length
    Write-Host ("built {0} ({1:N0} bytes, {2:N1} MiB)" -f $script:target, $size, ($size / 1MB))
}

if ($Acceptance) {
    Invoke-Phase 'acceptance' {
        $env:SSH_ACCEPTANCE = '1'
        $env:SSH_ACCEPTANCE_EXE = $script:target
        try {
            # The long-running core tests (host keys, key types, pixels, flood, five
            # tabs, ...) are TestCategory=Regression and run only with -Full.
            $filter = if ($Full) { 'TestCategory=Acceptance' } else { 'TestCategory=Acceptance&TestCategory!=Regression' }
            $trx = @(Get-TrxArgs 'acceptance')
            # The unit/live phase above built this project; on -NoTest it did not.
            [string[]]$noBuild = if ($NoTest) { @() } else { @('--no-build') }
            dotnet test tests\Ssh.Tests\Ssh.Tests.csproj -c Release @noBuild --filter $filter @trx
            if ($LASTEXITCODE -ne 0) { throw "acceptance tests failed ($LASTEXITCODE)" }
        }
        finally {
            Remove-Item Env:SSH_ACCEPTANCE, Env:SSH_ACCEPTANCE_EXE -ErrorAction SilentlyContinue
        }
    }
}

# What has moved since the pins were chosen: a newer SDK, a newer WindowsDesktop
# (WPF) runtime pack, outdated packages, a stable BenchmarkDotNet, or a change in
# dotnet/wpf#11842. Information only: a report never fails the build. It runs
# while the acceptance tests do, so its network probes are off the critical path.
if (-not $NoUpdateCheck) {
    $script:updateJob = Start-Job -ScriptBlock {
        param($script)
        & $script -Quiet
    } -ArgumentList (Join-Path $PSScriptRoot 'check-updates.ps1')
}

if ($script:updateJob) {
    Invoke-Phase 'update check' {
        try {
            Receive-Job -Job $script:updateJob -Wait -AutoRemoveJob | ForEach-Object { Write-Host $_ }
        }
        catch {
            Write-Warning "update check failed: $($_.Exception.Message)"
        }
        finally {
            $script:updateJob = $null
        }
    }
}

}
finally {
    # A failed phase still reports where the time went, and leaves no job behind.
    if ($script:updateJob) {
        try {
            Receive-Job -Job $script:updateJob -Wait | ForEach-Object { Write-Host $_ }
        }
        catch {
            Write-Warning "update check failed: $($_.Exception.Message)"
        }

        Remove-Job -Job $script:updateJob -Force -ErrorAction SilentlyContinue
        $script:updateJob = $null
    }

    $total.Stop()
    $sum = ($timings | Measure-Object -Property Seconds -Sum).Sum
    Write-Host ''
    Write-Host 'phase timings:'
    foreach ($entry in $timings) {
        Write-Host ("  {0,-14} {1,7:N1} s" -f $entry.Phase, $entry.Seconds)
    }
    Write-Host ("  {0,-14} {1,7:N1} s" -f 'overhead', ($total.Elapsed.TotalSeconds - $sum))
    Write-Host ("  {0,-14} {1,7:N1} s" -f 'total', $total.Elapsed.TotalSeconds)
}
