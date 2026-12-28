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
# %USERPROFILE%\focus.ps1 on the VM, and ci\infra.ps1 beside it, with
# ci\focus.ps1 -Install (TOOLING.md "Focused runs on the build VM").
$ErrorActionPreference = 'Stop'
# Keep the screen on and the PC awake for this run, and wake a screen that
# turned off while idle: Windows ends the request when this process exits, so
# the screen may still turn off between runs (the build laptop, 2026-12-15).
# A sleeping PC never gets this far: its sleep on AC must stay Never.
try {
    Add-Type -Namespace GlitchPipeCi -Name Power -MemberDefinition @'
[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);
[DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, System.UIntPtr extra);
'@
    # ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED
    $null = [GlitchPipeCi.Power]::SetThreadExecutionState([uint32]'0x80000003')
    # A one-pixel move there and back wakes the screen like touching the mouse.
    [GlitchPipeCi.Power]::mouse_event(1, 1, 0, 0, [UIntPtr]::Zero)
    [GlitchPipeCi.Power]::mouse_event(1, -1, 0, 0, [UIntPtr]::Zero)
}
catch {
    # Waking is a help, not a requirement: a run on a screen that stayed on goes on.
}
$repo = (Join-Path $env:USERPROFILE 'repos\shh')
# Installed beside this script: the checkout is still the last run's, whatever that was.
. (Join-Path $PSScriptRoot 'infra.ps1')
$fixtureUser = Get-InfraValue 'FIXTURE_USER'
$fixtureHost = Get-InfraValue 'FIXTURE_HOST'
$requestPath = (Join-Path $env:USERPROFILE 'focus-request.json')
$status = Join-Path $repo 'artifacts\focus.status'
New-Item -ItemType Directory -Force (Split-Path $status) | Out-Null

$id = '-'
function Write-Status([string]$text) {
    "$id $text" | Out-File $status -Append -Encoding utf8
}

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

    # A run started by the CI runner asks for a heartbeat (%USERPROFILE%\
    # focus-heartbeat.txt, written on every status poll). A cancelled Forgejo
    # job never tells the VM, so with no heartbeat for 30 seconds this task
    # stops its own run: the test processes, then itself. ci\focus.ps1 runs
    # ask for none. (Every runner call to the VM writes the heartbeat, about
    # every 10 s, so 30 s is two missed polls; the longest gap measured in a
    # nightly's busiest phase was 12.4 s: vetting K-10.)
    # build.ps1 runs inside this process, so a kill skips its finally: the
    # watchdog releases the container's run lock itself first when its holder
    # line names this process (vetting V12-2).
    if ($request.heartbeat -eq $true) {
        $heartbeat = (Join-Path $env:USERPROFILE 'focus-heartbeat.txt')
        Set-Content -Path $heartbeat -Value (Get-Date -Format o)
        $null = Start-Job -ArgumentList $PID, $heartbeat, $status, $id, $repo, $fixtureUser, $fixtureHost -ScriptBlock {
            param($parent, $beat, $statusFile, $runId, $repoDir, $fixtureUser, $fixtureHost)
            while ($true) {
                Start-Sleep -Seconds 5
                $age = if (Test-Path $beat) { ((Get-Date) - (Get-Item $beat).LastWriteTime).TotalSeconds } else { 9999 }
                if ($age -gt 30) {
                    "$runId focus done $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') failed: cancelled (no word from the runner for $([int]$age) s)" |
                        Out-File $statusFile -Append -Encoding utf8
                    # Only this run's processes (its build, tests and apps: the
                    # task's descendants), never another testhost, dotnet or
                    # GlitchPipe on the machine; not this watchdog's own process.
                    $all = @(Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId, CreationDate)
                    $born = ($all | Where-Object ProcessId -eq $parent).CreationDate
                    $tree = [System.Collections.Generic.HashSet[int]]::new()
                    $queue = [System.Collections.Generic.Queue[int]]::new()
                    $queue.Enqueue([int]$parent)
                    while ($queue.Count -gt 0) {
                        $p = $queue.Dequeue()
                        foreach ($child in $all | Where-Object { $_.ParentProcessId -eq $p -and $_.ProcessId -ne $PID -and $_.CreationDate -ge $born }) {
                            if ($tree.Add([int]$child.ProcessId)) { $queue.Enqueue([int]$child.ProcessId) }
                        }
                    }
                    foreach ($p in $tree) { Stop-Process -Id $p -Force -ErrorAction SilentlyContinue }
                    $fixture = Join-Path $repoDir '.fixture-host'
                    $null = & ssh.exe -i (Join-Path $fixture 'id_ed25519') -o IdentitiesOnly=yes -o "UserKnownHostsFile=$(Join-Path $fixture 'known_hosts')" `
                        -o BatchMode=yes -o ConnectTimeout=15 "$fixtureUser@$fixtureHost" `
                        "exec 9>/srv/shh/run.lock.guard; flock -w 60 9; if grep -q '^$env:COMPUTERNAME pid=$parent ' /srv/shh/run.lock/holder 2>/dev/null; then rm -rf /srv/shh/run.lock; fi" 2>&1
                    Stop-Process -Id $parent -Force -ErrorAction SilentlyContinue
                    return
                }
            }
        }
    }

    Set-Location $repo
    # --prune: a deleted branch 'files' would otherwise block 'files/copy' for good.
    git fetch -q --prune --tags --force origin 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'git fetch failed' }
    $ref = [string]$request.ref
    $target = (git rev-parse -q --verify "origin/$ref^{commit}" 2>$null)
    if (-not $target) { $target = (git rev-parse -q --verify "$ref^{commit}" 2>$null) }
    if (-not $target) { throw "no such ref '$ref'" }
    # The run before built exactly this commit (build.ps1 leaves its name in
    # artifacts\built.txt): keep that build.
    $builtMarker = Join-Path $repo 'artifacts\built.txt'
    $sameCommit = (Test-Path $builtMarker) -and ((Get-Content $builtMarker -Raw).Trim() -eq $target)
    git checkout -q --force --detach $target 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "git checkout $ref failed" }
    if ($sameCommit) {
        # Only the last run's own output goes: logs, TRX files, traces, zips.
        Get-ChildItem (Join-Path $repo 'artifacts') -Force -Exclude 'publish', 'built.txt', 'gate.status', 'focus.status' |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
    else {
        # The SSH.NET package survives: its own build.ps1 checks it against
        # the patch and rebuilds it when it is not the right one.
        git clean -q -xfd -e .fixture-host -e artifacts/focus.status -e external/sshnet/packages 2>&1 | Out-Null
    }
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
