# settings.ps1 - holds the user's startup programs back while a second Windows session opens, and brings them back.
# As the normal user; Windows PowerShell 5.1 and PowerShell 7.
#   settings.ps1 on | back | net | state
# "on" notes what was there in <folder>\held-back.json first. "back" is safe at any time, also with no note.
# "net" is "back" for the safety net's task: only for a note from before this sign-in, never one a run has just written.
# The output is generic; program and task names go only to N\lane.log.
param([Parameter(Mandatory, Position = 0)][ValidateSet('on', 'back', 'net', 'state')][string]$Action)

$ErrorActionPreference = 'Stop'
$folder = Join-Path $env:USERPROFILE 'second-session'
$note = Join-Path $folder 'held-back.json'
$log = Join-Path $folder 'lane.log'
$config = Join-Path $env:USERPROFILE 'second-session.json'
$run = 'Software\Microsoft\Windows\CurrentVersion\Run'
$approved = 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
# What Task Manager writes for "Disabled": the first byte 3, then a time, here none.
$off = [Convert]::ToBase64String([byte[]](3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0))

function Write-Lane([string]$Text) {
    if (-not (Test-Path $folder)) { return }
    try { "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $Text" | Out-File $log -Append -Encoding utf8 -ErrorAction Stop }
    catch { }
}
# Windows' own functions, not PowerShell's: those read [ ] in a name as a pattern.
function Use-Key([string]$Path, [bool]$Write, [scriptblock]$Do) {
    $key = if ($Write) { [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($Path) } else { [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($Path) }
    if ($key) { try { & $Do $key } finally { $key.Dispose() } }
}
function Get-Names([string]$Path) { Use-Key $Path $false { param($key) $key.GetValueNames() } }
# As text, "" for none.
function Get-Value([string]$Name) { [string](Use-Key $approved $false { param($key) $value = $key.GetValue($Name); if ($value -is [byte[]]) { [Convert]::ToBase64String($value) } }) }
function Set-Value([string]$Name, [string]$Text) {
    Use-Key $approved $true { param($key) if ($Text) { $key.SetValue($Name, [Convert]::FromBase64String($Text), 'Binary') } else { $key.DeleteValue($Name, $false) } }
}
function Split-Task([string]$Full) { $name = ($Full -split '\\')[-1]; @{ TaskPath = $Full.Substring(0, $Full.Length - $name.Length); TaskName = $name } }
function Get-HoldBack {
    $parsed = Get-Content $config -Raw -Encoding UTF8 | ConvertFrom-Json
    @($parsed.holdBack | Where-Object { $null -ne $_ -and [string]$_ -ne '' } | ForEach-Object { [string]$_ })
}

# Everything as noted, each part on its own; the note goes only when all is back.
function Restore-All {
    if (-not (Test-Path $note)) { return $true }
    try { $before = Get-Content $note -Raw -Encoding UTF8 | ConvertFrom-Json }
    catch { Write-Lane "not back: the note cannot be read: $_"; return $false }
    $failed = 0
    foreach ($entry in @($before.run)) {
        $name = ''
        try {
            if (-not $entry -or -not $entry.name) { throw 'the note has an entry without a name' }
            $name = [string]$entry.name
            # Changed by the user meanwhile: theirs stays.
            if ((Get-Value $name) -ceq $off) { Set-Value $name ([string]$entry.value) }
        }
        catch { $failed++; Write-Lane "not back: startup entry ${name}: $_" }
    }
    foreach ($full in @($before.tasks)) {
        try {
            if (-not $full) { throw 'the note has a task without a name' }
            $full = [string]$full
            $id = Split-Task $full
            $task = Get-ScheduledTask @id -ErrorAction SilentlyContinue
            if (-not $task) { Write-Lane "gone meanwhile: task $full" }
            # Not State: a task that is off says Running for as long as it still runs.
            elseif (-not $task.Settings.Enabled) { $null = Enable-ScheduledTask @id }
        }
        catch { $failed++; Write-Lane "not back: task ${full}: $_" }
    }
    if ($failed) { return $false }
    try { Remove-Item $note -ErrorAction Stop } catch { Write-Lane "not back: the note stays: $_"; return $false }
    return $true
}

if ($Action -eq 'on') {
    if (Test-Path $note) { 'an earlier run left its note: "back" first'; exit 1 }
    if (-not (Test-Path $config)) { 'not set up on this computer'; exit 1 }
    try {
        if (-not (Test-Path $folder)) { $null = New-Item -ItemType Directory -Path $folder -Force -ErrorAction Stop }
    }
    catch { 'the startup programs could not be held back'; exit 1 }
    try { $holdBack = @(Get-HoldBack) }
    catch {
        Write-Lane "on failed: the setup cannot be read: $_"
        'the setup file cannot be read'
        exit 1
    }
    $createdNote = $false
    try {
        # One that is off already, by the user or by this script's own value, needs nothing.
        $entries = @(foreach ($name in Get-Names $run) { $value = Get-Value $name; if ($value -cne $off) { @{ name = $name; value = $value } } })
        $tasks = @(foreach ($name in $holdBack) {
                $found = @(Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue)
                if (-not $found) { Write-Lane "no such task: $name" }
                $found | Where-Object { $_.Settings.Enabled } | ForEach-Object { $_.TaskPath + $_.TaskName }
            })
        # On the disk before anything changes: after a power cut the note is all there is.
        $bytes = [Text.UTF8Encoding]::new($false).GetBytes((@{ run = $entries; tasks = $tasks } | ConvertTo-Json -Depth 4))
        $file = [IO.File]::Create($note)
        $createdNote = $true
        try { $file.Write($bytes, 0, $bytes.Length); $file.Flush($true) } finally { $file.Dispose() }
    }
    catch {
        if ($createdNote) { try { Remove-Item $note -Force -ErrorAction Stop } catch { } }
        Write-Lane "on failed before any change: $_"
        'the startup programs could not be held back'
        exit 1
    }
    $failedKind = 'note'
    $failedAt = 'the note'
    try {
        foreach ($entry in $entries) {
            $failedKind = 'entry'
            $failedAt = "startup entry $($entry.name)"
            Set-Value $entry.name $off
        }
        foreach ($full in $tasks) {
            $failedKind = 'task'
            $failedAt = "task $full"
            $id = Split-Task $full
            $null = Disable-ScheduledTask @id
        }
    }
    catch {
        Write-Lane "on failed: ${failedAt}: $_"
        try { $null = Restore-All } catch { Write-Lane "not back: $_" }
        if ($failedKind -eq 'task') { 'a startup task could not be changed' } else { 'a startup program could not be held back' }
        exit 1
    }
    'held back'
    exit 0
}

# The oldest desktop is the normal session's; this task also starts in a second one.
function Get-SignIn {
    try { (Get-Process explorer -ErrorAction SilentlyContinue | Where-Object StartTime | Sort-Object StartTime | Select-Object -First 1).StartTime }
    catch { $null }
}
if ($Action -eq 'net' -and (Test-Path $note)) {
    $signIn = Get-SignIn
    $written = $null
    try { $written = (Get-Item $note -ErrorAction Stop).LastWriteTime } catch { }
    if (-not $signIn -or -not $written -or $written -ge $signIn) { 'a run is holding them back: left alone'; exit 0 }
    Write-Lane 'the safety net brings the startup programs back'
}

if ($Action -in 'back', 'net') {
    try { $back = Restore-All } catch { Write-Lane "back failed: $_"; $back = $false }
    if ($back) { 'as before'; exit 0 }
    'not everything is back, the note stays'
    exit 1
}

try {
    $entryNames = @(Get-Names $run)
    $held = 0
    foreach ($name in $entryNames) {
        $isOff = (Get-Value $name) -ceq $off
        if ($isOff) { $held++ }
        Write-Lane "state: startup entry ${name}: $(if ($isOff) { 'OFF' } else { 'on' })"
    }
    "startup entries: $($entryNames.Count), of them held back: $held"
    if (-not (Test-Path $config)) {
        'holdBack tasks: not set up'
    }
    else {
        try { $holdBack = @(Get-HoldBack) }
        catch {
            Write-Lane "state: the setup cannot be read: $_"
            'holdBack tasks: the setup file cannot be read'
            $holdBack = $null
        }
        if ($null -ne $holdBack) {
            $found = 0; $onCount = 0; $offCount = 0; $unmatched = 0
            foreach ($name in $holdBack) {
                $tasks = @(Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue)
                if (-not $tasks) { $unmatched++; Write-Lane "state: no such task: $name"; continue }
                foreach ($task in $tasks) {
                    $found++
                    $full = $task.TaskPath + $task.TaskName
                    if ($task.Settings.Enabled) { $onCount++; $status = 'on' } else { $offCount++; $status = 'OFF' }
                    Write-Lane "state: task ${full}: $status"
                }
            }
            "holdBack tasks: found $found, on $onCount, OFF $offCount, unmatched $unmatched"
        }
    }
    "note: $(Test-Path $note)"
}
catch {
    Write-Lane "state failed: $_"
    'the settings could not be read'
    exit 1
}
