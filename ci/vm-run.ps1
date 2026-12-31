#!/usr/bin/env pwsh
# vm-run.ps1 - what the build VM's gate.ps1 and focus.ps1 share: waking the
# screen and PC, the status lines, the runner's watchdog and the checkout.
# Installed as %USERPROFILE%\run.ps1 beside them and dot-sourced right after
# infra.ps1 (.\ci\focus.ps1 -Install copies it).

# Keep the screen on and the PC awake for this run, and wake a screen that
# turned off while idle: Windows ends the request when this process exits, so
# the screen may still turn off between runs (the build laptop, 2026-12-15).
# A sleeping PC never gets this far: its sleep on AC must stay Never.
function Enable-Awake {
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
}

# "$id $text", appended to $status: the caller's variables.
function Write-Status([string]$text) {
    "$id $text" | Out-File $status -Append -Encoding utf8
}

# A run started by the CI runner asks for a heartbeat: the runner writes
# %USERPROFILE%\<Kind>-heartbeat.txt on every status poll (every 10 s). A
# cancelled Forgejo job never tells the VM, so with no heartbeat for
# 30 seconds this task stops its own run: the test processes, then itself.
# (Every runner call to the VM writes the heartbeat, about every 10 s,
# so 30 s is two missed polls; the longest gap
# measured in a nightly's busiest phase was 12.4 s: vetting K-10.)
# vm-gate.ps1 and build.ps1 run inside this process, so a kill skips their
# finally: the watchdog releases the container's run lock itself first
# when its holder line names this process (vetting V12-2).
function Start-Watchdog([string]$Kind, [string]$Id, [string]$Status, [string]$Repo, [string]$FixtureUser, [string]$FixtureHost) {
    $heartbeat = (Join-Path $env:USERPROFILE "$Kind-heartbeat.txt")
    Set-Content -Path $heartbeat -Value (Get-Date -Format o)
    $shell = (Get-Process -Id $PID).Path
    $null = Start-Job -ArgumentList $Kind, $PID, $heartbeat, $Status, $Id, $Repo, $FixtureUser, $FixtureHost, $shell -ScriptBlock {
        param($kind, $parent, $beat, $statusFile, $runId, $repoDir, $fixtureUser, $fixtureHost, $shell)
        while ($true) {
            Start-Sleep -Seconds 5
            $age = if (Test-Path $beat) { ((Get-Date) - (Get-Item $beat).LastWriteTime).TotalSeconds } else { 9999 }
            if ($age -gt 30) {
                "$runId $kind done $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') failed: cancelled (no word from the runner for $([int]$age) s)" |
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
                # The second session's processes are not descendants of this
                # task: close it before the fixture lock goes back. 45 s at most.
                $lane = Join-Path $repoDir 'ci\second-session\lane.ps1'
                if (Test-Path -LiteralPath $lane) {
                    try {
                        $closeShell = if ($shell -and (Test-Path -LiteralPath $shell)) { $shell } else { 'pwsh' }
                        $closeArgs = "-NoProfile -NonInteractive -File `"$lane`" close"
                        $closer = Start-Process -FilePath $closeShell -ArgumentList $closeArgs -WindowStyle Hidden -PassThru
                        if (-not $closer.WaitForExit(45000)) {
                            try { $closer.Kill($true) } catch { }
                            try { Stop-Process -Id $closer.Id -Force -ErrorAction SilentlyContinue } catch { }
                        }
                    }
                    catch { }
                }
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

# Checks the ref out; $true when the last run's build of the same commit is kept.
function Set-Checkout([string]$Repo, [string]$Ref, [string]$Sha, [string]$Version, [string]$StatusFile) {
    Set-Location $Repo
    # --prune: a deleted branch 'files' would otherwise block 'files/copy' for good.
    git fetch -q --prune --tags --force origin 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'git fetch failed' }
    # The runner names the exact id it works for. Without one (a request written
    # by hand) a version is a tag, a branch is origin's tip, a commit itself.
    if ($Version -and $Sha -and (git rev-parse -q --verify "refs/tags/$Ref" 2>$null) -ne $Sha) {
        throw "tag $Ref moved since this run started"
    }
    $names = if ($Sha) { @($Sha) } elseif ($Version) { @("refs/tags/$Ref") } else { @("origin/$Ref", $Ref) }
    $target = $null
    foreach ($name in $names) {
        if (-not $target) { $target = (git rev-parse -q --verify "$name^{commit}" 2>$null) }
    }
    if (-not $target) { throw $(if ($Sha) { "'$Ref' is no longer at $Sha" } else { "no such ref '$Ref'" }) }
    # The run before built exactly this commit (build.ps1 leaves its name in
    # artifacts\built.txt): keep that build. Never for a release.
    $builtMarker = Join-Path $Repo 'artifacts\built.txt'
    $sameCommit = -not [string]$Version -and (Test-Path $builtMarker) -and
        ((Get-Content $builtMarker -Raw).Trim() -eq $target)
    git checkout -q --force --detach $target 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "git checkout $Ref failed" }
    if ($sameCommit) {
        # Only the last run's own output goes: logs, TRX files, traces, zips.
        Get-ChildItem (Join-Path $Repo 'artifacts') -Force -Exclude 'publish', 'built.txt', 'gate.status', 'focus.status' |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
    else {
        # Nothing from an earlier ref survives, except the fixture key, this
        # status file and the SSH.NET package (its own build.ps1 checks it
        # against the patch and rebuilds it when it is not the right one).
        git clean -q -xfd -e .fixture-host -e $StatusFile -e external/sshnet/packages 2>&1 | Out-Null
    }
    return $sameCommit
}
