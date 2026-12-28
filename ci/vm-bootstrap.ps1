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
# %USERPROFILE%\gate.ps1 on the VM, and ci\infra.ps1 beside it (TOOLING.md "CI").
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
$requestPath = (Join-Path $env:USERPROFILE 'gate-request.json')
$status = Join-Path $repo 'artifacts\gate.status'
New-Item -ItemType Directory -Force (Split-Path $status) | Out-Null

$id = '-'
function Write-Status([string]$text) {
    "$id $text" | Out-File $status -Append -Encoding utf8
}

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

    # A run started by the CI runner asks for a heartbeat: the runner writes
    # %USERPROFILE%\gate-heartbeat.txt on every status poll (every 10 s). A
    # cancelled Forgejo job never tells the VM, so with no heartbeat for
    # 30 seconds this task stops its own run: the test processes, then itself.
    # (Every runner call to the VM writes the heartbeat, about every 10 s,
    # so 30 s is two missed polls; the longest gap
    # measured in a nightly's busiest phase was 12.4 s: vetting K-10.)
    # vm-gate.ps1 and build.ps1 run inside this process, so a kill skips their
    # finally: the watchdog releases the container's run lock itself first
    # when its holder line names this process (vetting V12-2).
    if ($request.heartbeat -eq $true) {
        $heartbeat = (Join-Path $env:USERPROFILE 'gate-heartbeat.txt')
        Set-Content -Path $heartbeat -Value (Get-Date -Format o)
        $null = Start-Job -ArgumentList $PID, $heartbeat, $status, $id, $repo, $fixtureUser, $fixtureHost -ScriptBlock {
            param($parent, $beat, $statusFile, $runId, $repoDir, $fixtureUser, $fixtureHost)
            while ($true) {
                Start-Sleep -Seconds 5
                $age = if (Test-Path $beat) { ((Get-Date) - (Get-Item $beat).LastWriteTime).TotalSeconds } else { 9999 }
                if ($age -gt 30) {
                    "$runId gate done $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') failed: cancelled (no word from the runner for $([int]$age) s)" |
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
    # The runner names the exact id it works for. Without one (a request written
    # by hand) a version is a tag, a branch is origin's tip, a commit itself.
    $ref = [string]$request.ref
    $sha = [string]$request.sha
    if ($request.version -and $sha -and (git rev-parse -q --verify "refs/tags/$ref" 2>$null) -ne $sha) {
        throw "tag $ref moved since this run started"
    }
    $names = if ($sha) { @($sha) } elseif ($request.version) { @("refs/tags/$ref") } else { @("origin/$ref", $ref) }
    $target = $null
    foreach ($name in $names) {
        if (-not $target) { $target = (git rev-parse -q --verify "$name^{commit}" 2>$null) }
    }
    if (-not $target) { throw $(if ($sha) { "'$ref' is no longer at $sha" } else { "no such ref '$ref'" }) }
    # The run before built exactly this commit (build.ps1 leaves its name in
    # artifacts\built.txt): keep that build. Never for a release.
    $builtMarker = Join-Path $repo 'artifacts\built.txt'
    $sameCommit = -not [string]$request.version -and (Test-Path $builtMarker) -and
        ((Get-Content $builtMarker -Raw).Trim() -eq $target)
    git checkout -q --force --detach $target 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "git checkout $ref failed" }
    if ($sameCommit) {
        # Only the last run's own output goes: logs, TRX files, traces, zips.
        Get-ChildItem (Join-Path $repo 'artifacts') -Force -Exclude 'publish', 'built.txt', 'gate.status', 'focus.status' |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
        Write-Status "same commit as the last run: its build is kept"
    }
    else {
        # Nothing from an earlier ref survives, except the fixture key, this
        # status file and the SSH.NET package (its own build.ps1 checks it
        # against the patch and rebuilds it when it is not the right one).
        git clean -q -xfd -e .fixture-host -e artifacts/gate.status -e external/sshnet/packages 2>&1 | Out-Null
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
