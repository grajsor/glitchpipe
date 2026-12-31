#Requires -Version 7
# lane.ps1 - opens, uses, watches and closes the second Windows session for a test run.
#   lane.ps1 open
#   lane.ps1 start -Arguments <file> -Results <dir>
#   lane.ps1 wait -Results <dir> -Minutes 10
#   lane.ps1 close
# Public file: machine names, user names and program/task names never appear here
# or in what it prints; program and task names go only to N\lane.log.

param(
    [Parameter(Mandatory, Position = 0)][string]$Action,
    [string]$Arguments,
    [string]$Results,
    [double]$Minutes = 10
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$ProfileDir = $env:USERPROFILE
$N = Join-Path $ProfileDir 'second-session'
$ConfigPath = Join-Path $ProfileDir 'second-session.json'
$LaneLog = Join-Path $N 'lane.log'
$StatePath = Join-Path $N 'lane-open.json'
$WorkerStatePath = Join-Path $N 'worker.json'
$WorkerEnvPath = Join-Path $N 'worker-env.json'
$SessionPath = Join-Path $N 'session.txt'
$HostLog = Join-Path $N 'host.log'
# "opening <time>" while "open" runs, then the line it ended with.
$OpeningPath = Join-Path $N 'opening.txt'
$HostExe = Join-Path $N 'host\Host.exe'
$Settings = Join-Path $PSScriptRoot 'settings.ps1'
$Worker = Join-Path $PSScriptRoot 'worker.ps1'
$Repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$Utf8 = [System.Text.UTF8Encoding]::new($false)
$Inv = [System.Globalization.CultureInfo]::InvariantCulture

$AllowedEnvironment = @(
    'SSH_FIXTURE_REMOTE',
    'SSH_TEST_HOST',
    'SSH_FIXTURE_UP',
    'SSH_ACCEPTANCE',
    'SSH_ACCEPTANCE_EXE',
    'SSH_KEY_TRACE_DIR',
    'SSH_TEST_VERBOSE'
)

function Write-Lane {
    param([string]$Text)
    try {
        # None where no second session is set up: every run on such a machine calls "close" too.
        if (-not (Test-Path -LiteralPath $N -PathType Container)) {
            return
        }
        $stamp = [DateTime]::Now.ToString('yyyy-MM-dd HH:mm:ss', $Inv)
        [System.IO.File]::AppendAllText($LaneLog, "$stamp $Text`n", $Utf8)
    }
    catch {
    }
}

function Resolve-PathText {
    param([string]$Path)
    if ([string]::IsNullOrWhiteSpace($Path)) {
        return $null
    }
    return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
}

function Format-Utc {
    param([DateTime]$Time)
    return $Time.ToUniversalTime().ToString('o', $Inv)
}

function Parse-Utc {
    param([object]$Text)
    if ($null -eq $Text) {
        return [DateTime]::MinValue
    }
    # ConvertFrom-Json turns an ISO timestamp into a DateTime before it gets here.
    if ($Text -is [DateTime]) {
        return $Text.ToUniversalTime()
    }
    if ($Text -is [DateTimeOffset]) {
        return $Text.UtcDateTime
    }
    try {
        return [DateTime]::Parse([string]$Text, $Inv, [System.Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()
    }
    catch {
        return [DateTime]::MinValue
    }
}

function Read-State {
    if (-not (Test-Path -LiteralPath $StatePath -PathType Leaf)) {
        return $null
    }
    try {
        return ([System.IO.File]::ReadAllText($StatePath) | ConvertFrom-Json)
    }
    catch {
        Write-Lane "lane state unreadable: $($_.Exception.Message)"
        return $null
    }
}

function Write-State {
    param($State)
    if (-not (Test-Path -LiteralPath $N -PathType Container)) {
        $null = New-Item -ItemType Directory -Force -Path $N
    }
    $tmp = "$StatePath.tmp"
    $json = $State | ConvertTo-Json -Compress -Depth 4
    [System.IO.File]::WriteAllText($tmp, $json, $Utf8)
    Move-Item -LiteralPath $tmp -Destination $StatePath -Force
}

function Read-WorkerState {
    if (-not (Test-Path -LiteralPath $WorkerStatePath -PathType Leaf)) {
        return $null
    }
    try {
        return ([System.IO.File]::ReadAllText($WorkerStatePath) | ConvertFrom-Json)
    }
    catch {
        return $null
    }
}

function Get-SessionFileId {
    if (-not (Test-Path -LiteralPath $SessionPath -PathType Leaf)) {
        return 0
    }
    try {
        $text = ([System.IO.File]::ReadAllText($SessionPath)).Trim()
        $id = 0
        if ([int]::TryParse($text, [ref]$id) -and $id -gt 0) {
            return $id
        }
    }
    catch {
    }
    return 0
}

function Get-ProcessStartUtc {
    param([int]$ProcessId)
    try {
        $p = Get-Process -Id $ProcessId -ErrorAction Stop
        try {
            return $p.StartTime.ToUniversalTime()
        }
        finally {
            $p.Dispose()
        }
    }
    catch {
        return $null
    }
}

function Test-SameProcess {
    param([int]$ProcessId, [DateTime]$StartUtc)
    try {
        $p = Get-Process -Id $ProcessId -ErrorAction Stop
        try {
            $actual = $p.StartTime.ToUniversalTime()
            return ([Math]::Abs(($actual - $StartUtc).TotalSeconds) -lt 1.0)
        }
        finally {
            $p.Dispose()
        }
    }
    catch {
        return $false
    }
}

function Test-ProcessIdentity {
    param([int]$ProcessId, [object]$StartText)
    if ($ProcessId -le 0) {
        return $false
    }
    $start = Parse-Utc $StartText
    if ($start -eq [DateTime]::MinValue) {
        return $false
    }
    return Test-SameProcess $ProcessId $start
}

function Test-StateHostAlive {
    param($State)
    if ($null -eq $State -or -not $State.hostPid) {
        return $false
    }
    return Test-ProcessIdentity ([int]$State.hostPid) $State.hostStart
}

function Test-SessionHasProcesses {
    param([int]$SessionId)
    if ($SessionId -le 0) {
        return $false
    }
    try {
        foreach ($p in [System.Diagnostics.Process]::GetProcesses()) {
            try {
                if ($p.SessionId -eq $SessionId) {
                    return $true
                }
            }
            catch {
            }
            finally {
                $p.Dispose()
            }
        }
    }
    catch {
    }
    return $false
}

function Test-ChildSessionsOn {
    try {
        if (-not ('SecondSessionLane.Wts' -as [type])) {
            Add-Type -Namespace SecondSessionLane -Name Wts -MemberDefinition @'
[DllImport("wtsapi32.dll", SetLastError = true)]
[return: MarshalAs(UnmanagedType.Bool)]
public static extern bool WTSIsChildSessionsEnabled(out bool on);
'@
        }
        $on = $false
        if (-not [SecondSessionLane.Wts]::WTSIsChildSessionsEnabled([ref]$on)) {
            return $false
        }
        return [bool]$on
    }
    catch {
        Write-Lane "child sessions query failed: $($_.Exception.Message)"
        return $false
    }
}

function Get-MustNotRun {
    param([ref]$Ok)
    $Ok.Value = $false
    if (-not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) {
        return @()
    }
    try {
        $config = [System.IO.File]::ReadAllText($ConfigPath) | ConvertFrom-Json
        $names = @()
        if ($config.PSObject.Properties['mustNotRun']) {
            foreach ($item in @($config.mustNotRun)) {
                if ($null -ne $item -and "$item".Trim().Length -gt 0) {
                    $names += "$item".Trim()
                }
            }
        }
        $Ok.Value = $true
        return $names
    }
    catch {
        Write-Lane "configuration unreadable: $($_.Exception.Message)"
        return @()
    }
}

function Get-ForbiddenInSession {
    param([string[]]$Names, [int]$SessionId)
    $found = [System.Collections.Generic.List[string]]::new()
    if ($null -eq $Names -or $Names.Count -eq 0 -or $SessionId -le 0) {
        return @()
    }
    $patterns = @()
    foreach ($item in $Names) {
        $pattern = "$item".Trim()
        if ($pattern.Length -eq 0) {
            continue
        }
        $pattern = [regex]::Replace($pattern, '\.exe$', '', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        $patterns += $pattern
    }
    if ($patterns.Count -eq 0) {
        return @()
    }
    try {
        foreach ($process in [System.Diagnostics.Process]::GetProcesses()) {
            try {
                if ($process.SessionId -ne $SessionId) {
                    continue
                }
                $name = $process.ProcessName
                foreach ($pattern in $patterns) {
                    if ($name -like $pattern) {
                        if (-not $found.Contains($name)) {
                            $found.Add($name)
                        }
                        break
                    }
                }
            }
            catch {
            }
            finally {
                $process.Dispose()
            }
        }
    }
    catch {
        Write-Lane "process query failed: $($_.Exception.Message)"
    }
    return @($found | Sort-Object)
}

function Invoke-Settings {
    param([string]$ActionName)
    if (-not (Test-Path -LiteralPath $Settings -PathType Leaf)) {
        return @{ Code = 1; Output = 'settings.ps1 is missing' }
    }
    try {
        $global:LASTEXITCODE = 0
        $out = @(& $Settings $ActionName *>&1 | ForEach-Object { "$_" })
        $code = $LASTEXITCODE
        if ($null -eq $code) {
            $code = 0
        }
        return @{ Code = [int]$code; Output = ($out -join "`n") }
    }
    catch {
        return @{ Code = 1; Output = "$($_.Exception.Message)" }
    }
}

function Write-SettingsOutput {
    param([string]$ActionName, $Result)
    if ($null -eq $Result) {
        return
    }
    $text = ("$($Result.Output)").Trim()
    if ($text.Length -gt 0) {
        Write-Lane ("settings $ActionName said: " + ($text -replace "`r?`n", ' | '))
    }
}

function Write-HostLogTail {
    try {
        $lines = @(Get-Content -LiteralPath $HostLog -ErrorAction SilentlyContinue | Select-Object -Last 5)
        if ($lines.Count -gt 0) {
            Write-Lane ("host.log: " + ($lines -join ' | '))
        }
    }
    catch {
    }
}

function Get-HostLogLoginSession {
    param([int]$SkipLines)
    try {
        $lines = @(Get-Content -LiteralPath $HostLog -ErrorAction SilentlyContinue | Select-Object -Skip $SkipLines)
        for ($i = $lines.Count - 1; $i -ge 0; $i--) {
            if ("$($lines[$i])" -match 'logged in, session (\d+)') {
                return [int]$Matches[1]
            }
        }
    }
    catch {
    }
    return 0
}

function Invoke-HostClose {
    param([DateTime]$DeadlineUtc)
    if (-not (Test-Path -LiteralPath $HostExe -PathType Leaf)) {
        Write-Lane 'host close: the host program is missing'
        return $false
    }
    $outFile = Join-Path $N 'host-close.out'
    $errFile = Join-Path $N 'host-close.err'
    foreach ($file in @($outFile, $errFile)) {
        try {
            if (Test-Path -LiteralPath $file) {
                Remove-Item -LiteralPath $file -Force -ErrorAction Stop
            }
        }
        catch {
        }
    }
    $process = $null
    try {
        $process = Start-Process -FilePath $HostExe -ArgumentList @('close', "`"$N`"") -PassThru `
            -RedirectStandardOutput $outFile -RedirectStandardError $errFile -ErrorAction Stop
        $remaining = [int](($DeadlineUtc - [DateTime]::UtcNow).TotalMilliseconds)
        $waitMs = [int][Math]::Min(35000, [Math]::Max(500, $remaining - 3500))
        $exited = $process.WaitForExit($waitMs)
        if (-not $exited) {
            try {
                Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
            }
            catch {
            }
            Write-Lane 'host close: it did not end in time'
            return $false
        }
        $code = $process.ExitCode
        $said = ''
        try {
            $said = "$(Get-Content -LiteralPath $outFile -Raw -ErrorAction SilentlyContinue) $(Get-Content -LiteralPath $errFile -Raw -ErrorAction SilentlyContinue)".Trim()
        }
        catch {
        }
        if ($said.Length -gt 0) {
            Write-Lane ("host close said: " + ($said -replace "`r?`n", ' | '))
        }
        return ($code -eq 0)
    }
    catch {
        Write-Lane "host close failed: $($_.Exception.Message)"
        return $false
    }
    finally {
        if ($null -ne $process) {
            try {
                if (-not $process.HasExited) {
                    Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
                }
            }
            catch {
            }
            try {
                $process.Dispose()
            }
            catch {
            }
        }
    }
}

function Stop-NotedHost {
    param($State, [int]$WaitSeconds, [DateTime]$DeadlineUtc)
    if ($null -eq $State -or -not $State.hostPid) {
        return $true
    }
    $hostPid = [int]$State.hostPid
    $hostStart = Parse-Utc $State.hostStart
    if ($hostStart -eq [DateTime]::MinValue) {
        Write-Lane 'host stop: the noted host has no start time and is left alone'
        return $false
    }
    if (-not (Test-SameProcess $hostPid $hostStart)) {
        return $true
    }
    $now = [DateTime]::UtcNow
    $remaining = [int](($DeadlineUtc - $now).TotalMilliseconds)
    $limitMs = [int][Math]::Min($WaitSeconds * 1000, [Math]::Max(0, $remaining - 1500))
    $waitUntil = $now.AddMilliseconds($limitMs)
    while ([DateTime]::UtcNow -lt $waitUntil) {
        if (-not (Test-SameProcess $hostPid $hostStart)) {
            return $true
        }
        Start-Sleep -Milliseconds 200
    }
    if (-not (Test-SameProcess $hostPid $hostStart)) {
        return $true
    }
    try {
        Stop-Process -Id $hostPid -Force -ErrorAction Stop
    }
    catch {
        Write-Lane "host stop: could not stop the noted host: $($_.Exception.Message)"
    }
    $checkUntil = [DateTime]::UtcNow.AddSeconds(2)
    $bounded = $DeadlineUtc.AddMilliseconds(500)
    if ($checkUntil -gt $bounded) {
        $checkUntil = $bounded
    }
    while ([DateTime]::UtcNow -lt $checkUntil) {
        if (-not (Test-SameProcess $hostPid $hostStart)) {
            return $true
        }
        Start-Sleep -Milliseconds 100
    }
    return (-not (Test-SameProcess $hostPid $hostStart))
}

function Invoke-CloseLane {
    param([DateTime]$DeadlineUtc)
    $problems = [System.Collections.Generic.List[string]]::new()
    $state = Read-State
    $hadState = $null -ne $state
    $sessionId = 0
    $openAt = [DateTime]::MinValue
    $loggedIn = $false
    $fileSession = Get-SessionFileId
    if ($hadState) {
        $openAt = Parse-Utc $state.openAt
        try {
            if ($null -ne $state.sessionId) {
                $sessionId = [int]$state.sessionId
            }
        }
        catch {
            $sessionId = 0
        }
        if ($fileSession -gt 0) {
            $sessionId = $fileSession
        }
        $loggedIn = ($state.loggedIn -eq $true) -or ($fileSession -gt 0)
    }

    if ($hadState) {
        if ($loggedIn) {
            try {
                if (-not (Invoke-HostClose $DeadlineUtc)) {
                    $problems.Add('host close failed')
                }
            }
            catch {
                $problems.Add('host close failed')
                Write-Lane "host close raised: $($_.Exception.Message)"
            }
            try {
                if (-not (Stop-NotedHost $state 15 $DeadlineUtc)) {
                    $problems.Add('the noted host still runs')
                }
            }
            catch {
                $problems.Add('the noted host could not be stopped')
                Write-Lane "host stop raised: $($_.Exception.Message)"
            }
        }
        else {
            try {
                if (-not (Stop-NotedHost $state 15 $DeadlineUtc)) {
                    $problems.Add('the noted host still runs')
                }
            }
            catch {
                $problems.Add('the noted host could not be stopped')
                Write-Lane "host stop raised: $($_.Exception.Message)"
            }
            try {
                if (-not (Invoke-HostClose $DeadlineUtc)) {
                    $problems.Add('host close failed')
                }
            }
            catch {
                $problems.Add('host close failed')
                Write-Lane "host close raised: $($_.Exception.Message)"
            }
        }
    }

    try {
        $back = Invoke-Settings 'back'
        Write-SettingsOutput 'back' $back
        if ($back.Code -ne 0) {
            $problems.Add('settings back failed')
        }
    }
    catch {
        $problems.Add('settings back failed')
        Write-Lane "settings back raised: $($_.Exception.Message)"
    }

    $stillOpen = $false
    if ($hadState -and $sessionId -gt 0 -and $openAt -ne [DateTime]::MinValue) {
        try {
            $explorers = @(Get-Process -Name explorer -ErrorAction SilentlyContinue | Where-Object {
                try {
                    ($_.SessionId -eq $sessionId) -and ($_.StartTime.ToUniversalTime() -ge $openAt)
                }
                catch {
                    $false
                }
            })
            if ($explorers.Count -gt 0) {
                $stillOpen = $true
                Write-Lane 'still open'
            }
        }
        catch {
            Write-Lane "explorer check failed: $($_.Exception.Message)"
        }
    }

    if ($problems.Count -gt 0) {
        Write-Lane ("close problems: " + ($problems -join '; '))
    }
    if ($problems.Count -eq 0 -and -not $stillOpen) {
        if ($hadState) {
            try {
                Remove-Item -LiteralPath $StatePath -Force -ErrorAction Stop
            }
            catch {
                Write-Lane "state could not be removed: $($_.Exception.Message)"
            }
        }
        return $true
    }
    return $false
}

function Set-Opening {
    param([string]$Text)
    try {
        if (Test-Path -LiteralPath $N -PathType Container) {
            [System.IO.File]::WriteAllText($OpeningPath, $Text, $Utf8)
        }
    }
    catch {
        Write-Lane "opening.txt could not be written: $($_.Exception.Message)"
    }
}

# The nightly builds while "open" runs. Waits for its end, at most as long as it may take, and returns why there is
# no second session, or nothing.
function Wait-Opening {
    $waited = [System.Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $text = ''
        try {
            $text = [System.IO.File]::ReadAllText($OpeningPath).Trim()
        }
        catch [System.IO.FileNotFoundException], [System.IO.DirectoryNotFoundException] {
            return $null
        }
        catch {
        }
        if ($text -match '^one lane: ') {
            return $text
        }
        if ($text -and $text -notmatch '^opening (\S+)$') {
            return $null
        }
        if ($waited.Elapsed.TotalSeconds -gt 160 -or ($text -and [DateTime]::UtcNow -gt (Parse-Utc $Matches[1]).AddSeconds(160))) {
            Write-Lane 'start: open did not end'
            return 'one lane: the session did not open'
        }
        Start-Sleep -Milliseconds 250
    }
}

function Invoke-OpenLane {
    $openStart = [DateTime]::UtcNow
    $watchLimit = $openStart.AddSeconds(135)
    $cleanupDeadline = $openStart.AddSeconds(145)
    $earlierDeadline = $openStart.AddSeconds(35)
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    $state = $null
    $onAttempted = $false
    $failure = $null

    try {
        do {
            if (-not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) {
                $failure = 'not set up here'
                break
            }
            $configOk = $false
            $mustNotRun = @(Get-MustNotRun ([ref]$configOk))
            if (-not $configOk) {
                $failure = 'not set up here'
                break
            }

            if (-not (Test-ChildSessionsOn)) {
                $failure = 'child sessions are off'
                break
            }

            $closedEarlier = $false
            try {
                $closedEarlier = Invoke-CloseLane -DeadlineUtc $earlierDeadline
            }
            catch {
                Write-Lane "earlier close raised: $($_.Exception.Message)"
            }
            if (-not $closedEarlier) {
                $failure = 'the earlier run could not be closed'
                break
            }
            if ($clock.Elapsed.TotalSeconds -gt 42) {
                $failure = 'the earlier run could not be closed'
                break
            }

            try {
                if (-not (Test-Path -LiteralPath $N -PathType Container)) {
                    $null = New-Item -ItemType Directory -Force -Path $N -ErrorAction Stop
                }
                Copy-Item -LiteralPath $Settings -Destination (Join-Path $N 'settings.ps1') -Force -ErrorAction Stop
            }
            catch {
                Write-Lane "settings copy failed: $($_.Exception.Message)"
                $failure = 'the settings could not be copied'
                break
            }

            if (-not (Test-Path -LiteralPath $HostExe -PathType Leaf)) {
                $failure = 'the host program is missing'
                break
            }

            try {
                if (Test-Path -LiteralPath $SessionPath) {
                    Remove-Item -LiteralPath $SessionPath -Force -ErrorAction Stop
                }
            }
            catch {
                Write-Lane "session.txt could not be deleted: $($_.Exception.Message)"
                $failure = 'the session file could not be removed'
                break
            }

            $state = [ordered]@{
                openAt = Format-Utc $openStart
                hostPid = $null
                hostStart = $null
                loggedIn = $false
                sessionId = $null
            }
            try {
                Write-State $state
            }
            catch {
                Write-Lane "state could not be written: $($_.Exception.Message)"
                $failure = 'the lane state could not be saved'
                break
            }

            $onAttempted = $true
            $on = Invoke-Settings 'on'
            Write-SettingsOutput 'on' $on
            if ($on.Code -ne 0) {
                if ("$($on.Output)" -match 'a startup task could not be changed') {
                    $failure = 'a startup task could not be changed'
                }
                else {
                    $failure = 'the startup programs could not be held back'
                }
                break
            }

            $baselineLines = 0
            if (Test-Path -LiteralPath $HostLog) {
                $moved = $false
                try {
                    Move-Item -LiteralPath $HostLog -Destination (Join-Path $N 'host-before.log') -Force -ErrorAction Stop
                    $moved = $true
                }
                catch {
                }
                if (-not $moved) {
                    try {
                        $baselineLines = @(Get-Content -LiteralPath $HostLog -ErrorAction SilentlyContinue).Count
                    }
                    catch {
                        $baselineLines = 0
                    }
                    Write-Lane 'old host.log could not be moved; only new lines will be read'
                }
            }

            $hostProcess = $null
            try {
                $hostProcess = Start-Process -FilePath $HostExe -ArgumentList @('open', "`"$N`"") -PassThru -ErrorAction Stop
            }
            catch {
                Write-Lane "host start failed: $($_.Exception.Message)"
                $failure = 'the session did not open'
                break
            }
            $launchAt = [DateTime]::UtcNow
            $hostStart = $null
            for ($i = 0; $i -lt 20; $i++) {
                $hostStart = Get-ProcessStartUtc $hostProcess.Id
                if ($null -ne $hostStart) {
                    break
                }
                try {
                    if ($hostProcess.HasExited) {
                        break
                    }
                }
                catch {
                }
                Start-Sleep -Milliseconds 50
            }
            if ($null -ne $hostStart) {
                $state.hostPid = $hostProcess.Id
                $state.hostStart = Format-Utc $hostStart
                try {
                    Write-State $state
                }
                catch {
                    Write-Lane "state update failed: $($_.Exception.Message)"
                }
            }
            else {
                Write-Lane 'host process start time could not be read'
            }

            $loginDeadline = $launchAt.AddSeconds(30)
            $loginAt = $null
            $sessionId = 0
            while ([DateTime]::UtcNow -lt $loginDeadline) {
                $exited = $false
                try {
                    $exited = $hostProcess.HasExited
                }
                catch {
                }
                if ($exited) {
                    break
                }
                $sid = Get-SessionFileId
                if ($sid -gt 0 -and (Get-HostLogLoginSession $baselineLines) -eq $sid) {
                    $loginAt = [DateTime]::UtcNow
                    $sessionId = $sid
                    break
                }
                Start-Sleep -Milliseconds 100
            }
            if ($null -eq $loginAt) {
                Write-Lane 'no login was seen within 30 s'
                Write-HostLogTail
                $failure = 'the session did not open'
                break
            }

            $state.loggedIn = $true
            $state.sessionId = $sessionId
            try {
                Write-State $state
            }
            catch {
                Write-Lane "state update failed: $($_.Exception.Message)"
            }
            Write-Lane "logged in, session $sessionId"

            $backDue = $loginAt.AddSeconds(60)
            $watchEnd = $loginAt.AddSeconds(120)
            if ($watchEnd -gt $watchLimit) {
                $watchEnd = $watchLimit
            }
            if ($watchEnd -lt $backDue) {
                $watchEnd = $backDue
            }
            $nextCheck = $loginAt
            $backDone = $false
            $watchFailure = $null

            while ($true) {
                $now = [DateTime]::UtcNow
                if ($now -ge $nextCheck) {
                    $bad = @(Get-ForbiddenInSession $mustNotRun $sessionId)
                    if ($bad.Count -gt 0) {
                        Write-Lane ("a program that must not run there started: " + ($bad -join ', '))
                        $watchFailure = 'a program that must not run there started'
                        break
                    }
                    if (-not (Test-StateHostAlive $state)) {
                        Write-Lane 'the host ended while watching'
                        $watchFailure = 'the session did not open'
                        break
                    }
                    if (-not (Test-SessionHasProcesses $sessionId)) {
                        Write-Lane 'the session ended while watching'
                        $watchFailure = 'the session did not open'
                        break
                    }
                    while ($nextCheck -le $now) {
                        $nextCheck = $nextCheck.AddSeconds(3)
                    }
                }

                $now = [DateTime]::UtcNow
                if (-not $backDone -and $now -ge $backDue) {
                    $back = Invoke-Settings 'back'
                    Write-SettingsOutput 'back' $back
                    $backDone = $true
                    if ($back.Code -ne 0) {
                        Write-Lane 'settings back failed during the watch'
                        $watchFailure = 'the startup programs could not be brought back'
                        break
                    }
                    $now = [DateTime]::UtcNow
                }

                if ($now -ge $watchEnd -and $backDone) {
                    $bad = @(Get-ForbiddenInSession $mustNotRun $sessionId)
                    if ($bad.Count -gt 0) {
                        Write-Lane ("a program that must not run there started: " + ($bad -join ', '))
                        $watchFailure = 'a program that must not run there started'
                        break
                    }
                    if (-not (Test-StateHostAlive $state)) {
                        Write-Lane 'the host ended at the end of the watch'
                        $watchFailure = 'the session did not open'
                        break
                    }
                    if (-not (Test-SessionHasProcesses $sessionId)) {
                        Write-Lane 'the session ended at the end of the watch'
                        $watchFailure = 'the session did not open'
                        break
                    }
                    break
                }

                $target = $watchEnd
                if ($nextCheck -gt [DateTime]::UtcNow -and $nextCheck -lt $target) {
                    $target = $nextCheck
                }
                if (-not $backDone -and $backDue -gt [DateTime]::UtcNow -and $backDue -lt $target) {
                    $target = $backDue
                }
                $sleep = [int](($target - [DateTime]::UtcNow).TotalMilliseconds)
                if ($sleep -lt 10) {
                    $sleep = 10
                }
                if ($sleep -gt 1000) {
                    $sleep = 1000
                }
                Start-Sleep -Milliseconds $sleep
            }

            if ($null -ne $watchFailure) {
                $failure = $watchFailure
                break
            }
            Write-Lane 'second lane open'
        } while ($false)
    }
    catch {
        Write-Lane "open raised: $($_.Exception.Message)"
        if ($null -eq $failure) {
            $failure = 'the session did not open'
        }
    }
    finally {
        if ($onAttempted -and $null -ne $failure) {
            try {
                if (-not (Invoke-CloseLane -DeadlineUtc $cleanupDeadline)) {
                    Write-Lane 'open cleanup: close ended with failures'
                }
            }
            catch {
                Write-Lane "open cleanup raised: $($_.Exception.Message)"
            }
        }
    }

    if ($null -ne $failure) {
        return @{ Code = 1; Message = "one lane: $failure" }
    }
    return @{ Code = 0; Message = 'second lane: open' }
}

function Quote-Argument {
    param([string]$Value)
    $escaped = [regex]::Replace($Value, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

function Get-SecondLaneTraceDir {
    $base = [Environment]::GetEnvironmentVariable('SSH_KEY_TRACE_DIR', 'Process')
    if (-not [string]::IsNullOrWhiteSpace($base)) {
        $baseFull = Resolve-PathText $base
    }
    else {
        $baseFull = Join-Path $Repo 'artifacts\key-traces'
    }
    return (Join-Path $baseFull 'second-lane')
}

function Stop-StartedWorkerIfAny {
    param([string]$ExpectedResults)
    $workerState = Read-WorkerState
    if ($null -eq $workerState -or -not $workerState.pid -or -not $workerState.start) {
        return
    }
    if ($workerState.results -and ([string]$workerState.results -ine $ExpectedResults)) {
        return
    }
    $workerPid = [int]$workerState.pid
    if (-not (Test-ProcessIdentity $workerPid $workerState.start)) {
        return
    }
    try {
        Stop-Process -Id $workerPid -Force -ErrorAction Stop
        Write-Lane "start: stopped worker $workerPid after it did not signal"
    }
    catch {
        Write-Lane "start: could not stop worker ${workerPid}: $($_.Exception.Message)"
    }
}

function Invoke-StartLane {
    param([string]$ArgumentsPath, [string]$ResultsPath)
    $failure = $null
    $startedSeen = $false
    $registered = $null
    $folder = $null
    $taskName = 'second-session-lane'
    $workerTaskLaunched = $false
    $fullResults = $null
    $fullArgs = $null
    $sessionId = 0

    try {
        if ([string]::IsNullOrWhiteSpace($ResultsPath)) {
            return @{ Code = 1; Message = 'one lane: the tests could not be started' }
        }
        $fullResults = Resolve-PathText $ResultsPath
        if (-not $fullResults) {
            return @{ Code = 1; Message = 'one lane: the tests could not be started' }
        }
        try {
            if (-not (Test-Path -LiteralPath $fullResults -PathType Container)) {
                $null = New-Item -ItemType Directory -Force -Path $fullResults -ErrorAction Stop
            }
            foreach ($name in @('started.txt', 'done.txt')) {
                $file = Join-Path $fullResults $name
                if (Test-Path -LiteralPath $file) {
                    Remove-Item -LiteralPath $file -Force -ErrorAction Stop
                }
            }
        }
        catch {
            Write-Lane "start: results folder could not be prepared: $($_.Exception.Message)"
            return @{ Code = 1; Message = 'one lane: the tests could not be started' }
        }

        if ([string]::IsNullOrWhiteSpace($ArgumentsPath)) {
            return @{ Code = 1; Message = 'one lane: the tests could not be started' }
        }
        $fullArgs = Resolve-PathText $ArgumentsPath
        if (-not (Test-Path -LiteralPath $fullArgs -PathType Leaf)) {
            Write-Lane 'start: the arguments file is missing'
            return @{ Code = 1; Message = 'one lane: the tests could not be started' }
        }
        if (-not (Test-Path -LiteralPath $Worker -PathType Leaf)) {
            Write-Lane 'start: worker.ps1 is missing'
            return @{ Code = 1; Message = 'one lane: the tests could not be started' }
        }

        $notOpened = Wait-Opening
        if ($notOpened) {
            return @{ Code = 1; Message = $notOpened }
        }
        $state = Read-State
        $fileSession = Get-SessionFileId
        $sessionOpen = ($null -ne $state) -and ($state.loggedIn -eq $true) -and ($fileSession -gt 0) -and
            ($null -ne $state.hostPid) -and (Test-StateHostAlive $state) -and (Test-SessionHasProcesses $fileSession)
        if (-not $sessionOpen) {
            Write-Lane 'start: no second session is open'
            return @{ Code = 1; Message = 'one lane: no second session is open' }
        }
        $sessionId = $fileSession

        $configOk = $false
        $mustNotRun = @(Get-MustNotRun ([ref]$configOk))
        if (-not $configOk) {
            Write-Lane 'start: configuration is missing'
            return @{ Code = 1; Message = 'one lane: not set up here' }
        }
        $bad = @(Get-ForbiddenInSession $mustNotRun $sessionId)
        if ($bad.Count -gt 0) {
            Write-Lane ("a program that must not run there started: " + ($bad -join ', '))
            try {
                if (-not (Invoke-CloseLane -DeadlineUtc ([DateTime]::UtcNow.AddSeconds(60)))) {
                    Write-Lane 'start: close after a forbidden program ended with failures'
                }
            }
            catch {
                Write-Lane "start: close after a forbidden program raised: $($_.Exception.Message)"
            }
            return @{ Code = 1; Message = 'one lane: a program that must not run there started' }
        }

        $traceDir = Get-SecondLaneTraceDir
        $envValues = [ordered]@{}
        foreach ($name in $AllowedEnvironment) {
            $value = [Environment]::GetEnvironmentVariable($name, 'Process')
            if ($name -ne 'SSH_KEY_TRACE_DIR' -and -not [string]::IsNullOrEmpty($value)) {
                $envValues[$name] = $value
            }
        }
        $envValues['SSH_KEY_TRACE_DIR'] = $traceDir

        try {
            if (-not (Test-Path -LiteralPath $N -PathType Container)) {
                $null = New-Item -ItemType Directory -Force -Path $N -ErrorAction Stop
            }
            if (-not (Test-Path -LiteralPath $traceDir -PathType Container)) {
                $null = New-Item -ItemType Directory -Force -Path $traceDir -ErrorAction Stop
            }
            $envJson = $envValues | ConvertTo-Json -Compress -Depth 3
            [System.IO.File]::WriteAllText($WorkerEnvPath, $envJson, $Utf8)
            if (Test-Path -LiteralPath $WorkerStatePath) {
                Remove-Item -LiteralPath $WorkerStatePath -Force -ErrorAction Stop
            }
        }
        catch {
            Write-Lane "start: hand-over files could not be written: $($_.Exception.Message)"
            return @{ Code = 1; Message = 'one lane: the tests could not be started' }
        }

        $userId = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
        $service = New-Object -ComObject 'Schedule.Service'
        $service.Connect()
        $folder = $service.GetFolder('\')
        try {
            $folder.DeleteTask($taskName, 0) | Out-Null
        }
        catch {
        }

        $workerArgs = "--headless powershell.exe -NoProfile -File $(Quote-Argument $Worker) -Session $sessionId -Arguments $(Quote-Argument $fullArgs) -Environment $(Quote-Argument $WorkerEnvPath) -Results $(Quote-Argument $fullResults)"
        $escapedArgs = [System.Security.SecurityElement]::Escape($workerArgs)
        $escapedRepo = [System.Security.SecurityElement]::Escape($Repo)
        $escapedUser = [System.Security.SecurityElement]::Escape($userId)
        $taskXml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>second-session lane tests</Description>
  </RegistrationInfo>
  <Triggers />
  <Principals>
    <Principal id="Author">
      <UserId>$escapedUser</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>true</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>conhost.exe</Command>
      <Arguments>$escapedArgs</Arguments>
      <WorkingDirectory>$escapedRepo</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
"@
        $registered = $folder.RegisterTask($taskName, $taskXml, 6, $userId, $null, 3, $null)
        $workerTaskLaunched = $true
        $null = $registered.RunEx($null, 4, $sessionId, $null)

        $startedPath = Join-Path $fullResults 'started.txt'
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while ([DateTime]::UtcNow -lt $deadline) {
            if (Test-Path -LiteralPath $startedPath -PathType Leaf) {
                $startedSeen = $true
                break
            }
            Start-Sleep -Milliseconds 100
        }
    }
    catch {
        Write-Lane "start failed: $($_.Exception.Message)"
        $failure = 'the tests did not start'
    }
    finally {
        if ($null -ne $registered -and $null -ne $folder) {
            $deleted = $false
            for ($attempt = 1; $attempt -le 5; $attempt++) {
                try {
                    $folder.DeleteTask($taskName, 0) | Out-Null
                    $deleted = $true
                    break
                }
                catch {
                    Start-Sleep -Milliseconds 200
                }
            }
            if (-not $deleted) {
                Write-Lane "start: could not delete task $taskName"
            }
        }
        if (-not $startedSeen -and $workerTaskLaunched -and $null -ne $fullResults) {
            try {
                Stop-StartedWorkerIfAny $fullResults
                # One that comes up only now finds nothing to run: the normal session runs its tests.
                Remove-Item -LiteralPath $fullArgs -Force -ErrorAction SilentlyContinue
            }
            catch {
                Write-Lane "start: stopping an unstarted worker raised: $($_.Exception.Message)"
            }
        }
    }

    if ($startedSeen) {
        Write-Lane "tests started in session $sessionId"
        return @{ Code = 0; Message = $null }
    }
    if ($null -eq $failure) {
        $failure = 'the tests did not start'
    }
    Write-Lane "start: $failure"
    return @{ Code = 1; Message = "one lane: $failure" }
}

function Invoke-WaitLane {
    param([string]$ResultsPath, [double]$LimitMinutes)
    try {
        if ([string]::IsNullOrWhiteSpace($ResultsPath)) {
            return 2
        }
        $fullResults = Resolve-PathText $ResultsPath
        if (-not $fullResults) {
            return 2
        }
        $donePath = Join-Path $fullResults 'done.txt'
        $wait = [Math]::Max(0.0, $LimitMinutes)
        $deadline = [DateTime]::UtcNow.AddMinutes($wait)
        $nextNews = [DateTime]::MinValue
        while ($true) {
            $state = Read-State
            if ($null -eq $state -or $state.loggedIn -ne $true) {
                Write-Lane 'wait: no open session'
                return 2
            }
            if (-not (Test-StateHostAlive $state)) {
                Write-Lane 'wait: host gone'
                return 2
            }
            $sessionId = Get-SessionFileId
            if ($sessionId -le 0) {
                try {
                    if ($null -ne $state.sessionId) {
                        $sessionId = [int]$state.sessionId
                    }
                }
                catch {
                    $sessionId = 0
                }
            }
            if ($sessionId -le 0 -or -not (Test-SessionHasProcesses $sessionId)) {
                Write-Lane 'wait: session gone'
                return 2
            }
            # A dead Host or session is a break-off even if the disconnected
            # worker wrote failed results and done.txt first.
            if (Test-Path -LiteralPath $donePath -PathType Leaf) {
                Write-Lane 'wait: done'
                return 0
            }
            $workerState = Read-WorkerState
            if ($null -eq $workerState -or -not $workerState.pid -or -not $workerState.start -or
                -not (Test-ProcessIdentity ([int]$workerState.pid) $workerState.start)) {
                if (Test-Path -LiteralPath $donePath -PathType Leaf) {
                    Write-Lane 'wait: done'
                    return 0
                }
                Write-Lane 'wait: worker gone'
                return 2
            }
            $now = [DateTime]::UtcNow
            if ($now -ge $deadline) {
                Write-Lane 'wait: time up'
                return 2
            }
            if ($now -ge $nextNews) {
                $nextNews = $now.AddSeconds(20)
                $done = @(Get-Content -LiteralPath (Join-Path $fullResults 'console.log') -ErrorAction SilentlyContinue |
                    Where-Object { $_ -match '^\s+(Passed|Failed|Skipped) \w' }).Count
                # To the host: what this function returns is its exit code.
                Write-Host "second session: $done window tests done there, still running"
            }
            $sleep = [int][Math]::Min(500, [Math]::Max(10, ($deadline - $now).TotalMilliseconds))
            Start-Sleep -Milliseconds $sleep
        }
    }
    catch {
        Write-Lane "wait raised: $($_.Exception.Message)"
        return 2
    }
}

$exitCode = 1
$line = $null
try {
    switch ($Action.ToLowerInvariant()) {
        'open' {
            Set-Opening "opening $(Format-Utc ([DateTime]::UtcNow))"
            $result = Invoke-OpenLane
            $line = $result.Message
            Set-Opening $line
            $exitCode = [int]$result.Code
        }
        'start' {
            $result = Invoke-StartLane -ArgumentsPath $Arguments -ResultsPath $Results
            $line = $result.Message
            $exitCode = [int]$result.Code
        }
        'wait' {
            if ([string]::IsNullOrWhiteSpace($Results)) {
                $exitCode = 2
            }
            else {
                $exitCode = [int](Invoke-WaitLane -ResultsPath $Results -LimitMinutes $Minutes)
            }
        }
        'close' {
            $code = 1
            try {
                # The watchdog of a cancelled run gives this 45 s, and the startup programs come back last.
                if (Invoke-CloseLane -DeadlineUtc ([DateTime]::UtcNow.AddSeconds(30))) {
                    $code = 0
                }
            }
            catch {
                Write-Lane "close raised: $($_.Exception.Message)"
            }
            $exitCode = $code
        }
        default {
            $line = 'one lane: unknown action'
            $exitCode = 1
        }
    }
}
catch {
    Write-Lane "lane ${Action} failed: $($_.Exception.Message)"
    if ($Action -eq 'open') {
        $line = 'one lane: the session did not open'
        $exitCode = 1
    }
    elseif ($Action -eq 'start') {
        $line = 'one lane: the tests could not be started'
        $exitCode = 1
    }
    elseif ($Action -eq 'wait') {
        $exitCode = 2
    }
    else {
        $exitCode = 1
    }
}

if ($null -ne $line -and $line.Length -gt 0) {
    Write-Output $line
}
exit $exitCode
