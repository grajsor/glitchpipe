#!/usr/bin/env pwsh
# fixture-lock.ps1 - the fixture container's run lock, /srv/shh/run.lock.
#
#   .\ci\fixture-lock.ps1 take       # before a dotnet test against the container
#   .\ci\fixture-lock.ps1 release    # after it, in the same shell
#
# The container is one fixture for every machine and every test process: a run
# that restarts its daemons or kills sessions (up.sh, down.sh, ssh_kill.sh,
# rdp_end.sh) must be alone on it (vetting K-2, L-16). build.ps1 takes the lock
# itself whenever SSH_FIXTURE_REMOTE is set (it dot-sources this file); a test
# run by hand against the container takes it here, in the shell that runs the
# tests, and releases it there (TOOLING.md "The fixture").
#
# Taking it is one ssh call that runs under flock on the container: an atomic
# mkdir of run.lock, or, when the holder file has not been touched for 10
# minutes by the container's clock, the stale lock moved aside and a new one
# made in the same step. The holder line names the machine, the PowerShell
# process that holds it, the start and the ref; a background job touches it
# every 60 s while that process lives. A held lock is waited for, 30 s at a
# time, up to 20 minutes; an unreachable container or any other error fails at
# once.
[CmdletBinding()]
param(
    [Parameter(Position = 0)][ValidateSet('take', 'release', '')][string]$FixtureLockAction = '',
    [string]$FixtureLockRemote = $env:SSH_FIXTURE_REMOTE
)

$script:fixtureLockJob = 'shh-fixture-lock'

# The ssh options for the container: the checkout's own .fixture-host key,
# else the main checkout's (a git worktree has none of its own). -n: no input.
# Windows' ssh.exe has waited on the scheduled task's input after the command had
# finished (focus 696), as in tests/sshd/sync.ps1; a dead connection ends in a minute.
function Get-FixtureSshArgs {
    param([string]$Root)
    $fixture = Join-Path $Root '.fixture-host'
    if (-not (Test-Path (Join-Path $fixture 'id_ed25519'))) {
        $common = & git -C $Root rev-parse --path-format=absolute --git-common-dir 2>$null
        if ($LASTEXITCODE -eq 0 -and $common) {
            $fixture = Join-Path (Split-Path (($common -join '').Trim())) '.fixture-host'
        }
    }

    return @(
        '-n',
        '-i', (Join-Path $fixture 'id_ed25519'),
        '-o', 'IdentitiesOnly=yes',
        '-o', "UserKnownHostsFile=$(Join-Path $fixture 'known_hosts')",
        '-o', 'StrictHostKeyChecking=accept-new',
        '-o', 'BatchMode=yes',
        '-o', 'ConnectTimeout=15',
        '-o', 'ServerAliveInterval=15',
        '-o', 'ServerAliveCountMax=4'
    )
}

# The start of the holder line: this machine and this PowerShell process.
# build.ps1 runs in the process that started it, so the VM's watchdogs
# (vm-bootstrap.ps1, vm-focus.ps1) know their own run's lock by this.
function Get-FixtureLockOwner {
    return "$env:COMPUTERNAME pid=$PID"
}

# How long one ssh call may take: 15 s to connect and 60 s for the guard, with room.
$script:fixtureLockSshSeconds = 120

# Runs one command on the container; its lines (stderr too) and exit code, -1
# when it was ended at the limit: ssh.exe once never exited after its command
# was done and held a tested release for 17 minutes (run 832). Not with &, which
# leaves its exit code in $LASTEXITCODE: the gate reads that last, so a lock that
# was not released failed a green run.
function Invoke-FixtureLockSsh {
    param([string]$Remote, [string[]]$SshArgs, [string]$Command)
    $start = [System.Diagnostics.ProcessStartInfo]::new('ssh.exe')
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in @($SshArgs) + $Remote + $Command) { $start.ArgumentList.Add($argument) }
    $ssh = [System.Diagnostics.Process]::Start($start)
    try {
        $ssh.StandardInput.Close()
        $reads = [System.Threading.Tasks.Task[]]@($ssh.StandardOutput.ReadToEndAsync(), $ssh.StandardError.ReadToEndAsync())
        $ended = $ssh.WaitForExit($script:fixtureLockSshSeconds * 1000)
        if (-not $ended) { $ssh.Kill($true) }
        $read = [System.Threading.Tasks.Task]::WaitAll($reads, 5000)
        $text = if ($read) { "$($reads[0].Result)`n$($reads[1].Result)" } else { '' }
        $lines = @($text -split '\r?\n' | ForEach-Object { $_.Trim() } |
                Where-Object { $_ -and $_ -notmatch 'post-quantum|store now|server may need' })
        if (-not $ended) { $lines += "ssh did not end within $($script:fixtureLockSshSeconds) s and was stopped" }
        return [pscustomobject]@{ Code = $(if ($ended) { $ssh.ExitCode } else { -1 }); Lines = $lines }
    }
    finally {
        $ssh.Dispose()
    }
}

# Touches the holder file every 60 s while the owner process lives and the
# lock is still its own. A holder that stops touching it (killed, powered off,
# cut off) leaves a lock that the next run takes over after 10 minutes.
function Start-FixtureLockHeartbeat {
    param([string]$Remote, [string[]]$SshArgs)
    Get-Job -Name $script:fixtureLockJob -ErrorAction SilentlyContinue | Remove-Job -Force -ErrorAction SilentlyContinue
    $touch = "grep -q '^$(Get-FixtureLockOwner) ' /srv/shh/run.lock/holder 2>/dev/null && touch /srv/shh/run.lock/holder"
    $null = Start-Job -Name $script:fixtureLockJob -ArgumentList $Remote, $SshArgs, $PID, $touch -ScriptBlock {
        param($remote, $sshArgs, $owner, $touch)
        while (Get-Process -Id $owner -ErrorAction SilentlyContinue) {
            Start-Sleep -Seconds 60
            $null = & ssh.exe @sshArgs $remote $touch 2>&1
        }
    }
}

function Enter-FixtureLock {
    param([string]$Remote, [string[]]$SshArgs, [string]$Ref)
    $short = if ($Ref) { $Ref.Substring(0, [Math]::Min(7, $Ref.Length)) } else { 'unknown' }
    $holder = "$(Get-FixtureLockOwner) started=$([DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')) ref=$short"
    # It goes into a single-quoted shell string on the container.
    if ($holder -notmatch '^[\w .:=-]+$') { throw "the fixture lock's holder line has an unexpected character: $holder" }

    # One step under the container's flock: take the lock, or take a stale one
    # over (its holder untouched for 10 minutes), or say who holds it. Any
    # other failure (no /srv/shh that can be made, a read-only or full disk, a
    # holder file that cannot be written) exits non-zero with the reason.
    $take = @(
        'L=/srv/shh/run.lock'
        'O='
        'T=lock-taken'
        'mkdir -p /srv/shh || exit 3'
        'exec 9>/srv/shh/run.lock.guard || exit 3'
        'flock -w 60 9 || { echo the lock guard /srv/shh/run.lock.guard stayed busy for 60 s >&2; exit 3; }'
        'if E=$(mkdir $L 2>&1) || { [ ! -e $L ] && E=$(mkdir $L 2>&1); }; then :; elif [ ! -d $L ]; then echo $E >&2; exit 3; else A=$L/holder; [ -f $A ] || A=$L; if ! find $A -maxdepth 0 -mmin +10 | grep -q .; then echo lock-held $(cat $L/holder 2>/dev/null || echo unknown); exit 0; fi; O=$(cat $L/holder 2>/dev/null || echo unknown); mv $L $L.stale.$$ && rm -rf $L.stale.$$ && mkdir $L || { echo the stale lock could not be replaced >&2; exit 3; }; T=lock-taken-stale; fi'
        "printf '%s\n' '$holder' > `$L/holder || { rm -rf `$L; echo the holder file could not be written, so the lock was removed >&2; exit 4; }"
        'echo $T $O'
    ) -join '; '

    $deadline = (Get-Date).AddMinutes(20)
    $printed = $false
    while ($true) {
        $answer = Invoke-FixtureLockSsh $Remote $SshArgs $take
        $text = $answer.Lines -join ' / '
        # The answer counts, also from an ssh that had to be stopped after it: a
        # lock that was taken and then given up here would block the next run.
        $line = [string](@($answer.Lines | Where-Object { $_ -match '^lock-(taken|taken-stale|held)( |$)' }) | Select-Object -Last 1)
        if (-not $line) {
            if ($answer.Code -eq 255) { throw "the fixture container $Remote cannot be reached to take its lock: $text" }
            if ($answer.Code -ne 0) { throw "the fixture lock on $Remote could not be taken (exit $($answer.Code)): $text" }
        }

        if ($line -match '^lock-taken-stale (.*)$') {
            Write-Host "fixture lock: the stale lock of $($Matches[1]) (untouched for 10 minutes) was taken over"
        }

        if ($line -match '^lock-taken') {
            Start-FixtureLockHeartbeat $Remote $SshArgs
            Write-Host "fixture lock: taken by $holder"
            return
        }

        if ($line -notmatch '^lock-held ?(.*)$') { throw "the fixture lock on ${Remote}: an answer that is neither taken nor held: $text" }
        $current = if ($Matches[1]) { $Matches[1] } else { 'unknown' }
        if (-not $printed) {
            Write-Host "fixture lock: held by $current; waiting up to 20 minutes"
            $printed = $true
        }

        if ((Get-Date) -ge $deadline) {
            throw "the fixture is in use by $current"
        }

        Start-Sleep -Seconds 30
    }
}

# Stops the heartbeat and removes the lock when its holder is this process.
# True when it removed it.
function Exit-FixtureLock {
    param([string]$Remote, [string[]]$SshArgs)
    Get-Job -Name $script:fixtureLockJob -ErrorAction SilentlyContinue | Remove-Job -Force -ErrorAction SilentlyContinue
    $release = "exec 9>/srv/shh/run.lock.guard; flock -w 60 9; if grep -q '^$(Get-FixtureLockOwner) ' /srv/shh/run.lock/holder 2>/dev/null; then rm -rf /srv/shh/run.lock && echo lock-released; fi"
    $answer = Invoke-FixtureLockSsh $Remote $SshArgs $release
    if ($answer.Code -ne 0) {
        Write-Warning "the fixture lock could not be released (exit $($answer.Code)): $($answer.Lines -join ' / ')"
    }

    return [bool](@($answer.Lines) -contains 'lock-released')
}

if ($FixtureLockAction) {
    $ErrorActionPreference = 'Stop'
    if (-not $FixtureLockRemote) { throw 'fixture-lock.ps1: set SSH_FIXTURE_REMOTE=user@host (the container)' }
    $repo = Split-Path $PSScriptRoot
    $lockSshArgs = Get-FixtureSshArgs $repo
    if ($FixtureLockAction -eq 'take') {
        Enter-FixtureLock $FixtureLockRemote $lockSshArgs (& git -C $repo rev-parse HEAD 2>$null)
        Write-Host 'release it from this shell when the tests end: .\ci\fixture-lock.ps1 release'
    }
    elseif (Exit-FixtureLock $FixtureLockRemote $lockSshArgs) {
        Write-Host 'fixture lock: released'
    }
    else {
        Write-Host 'fixture lock: this shell held none'
    }
}
