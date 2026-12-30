#!/usr/bin/env pwsh
# focus.ps1 - a focused test run on the build VM, from the development machine:
# only the tests a filter names, against the fixture container, in the VM's
# unlocked console session. Never the full gate (that is CI's, TOOLING.md "CI").
#
#   .\ci\focus.ps1 -Install                      # once, and after changing ci\vm-focus.ps1, ci\vm-bootstrap.ps1, ci\vm-probe.ps1, ci\vm-run.ps1 (installed as run.ps1) or ci\infra.ps1
#   .\ci\focus.ps1 -Ref ui-redo -Filter "FullyQualifiedName~Ssh.Tests.LayoutTests." [-Catalogue] [-WindowsRdp]
#
# The ref must be pushed. It refuses to start while shh-gate or shh-focus runs,
# waits for the verdict (at most 50 minutes, 20 of them for the fixture lock),
# and unpacks the run's zip (log, TRX files, catalogue PNGs) into -Out, default
# artifacts\focus-<id>.
[CmdletBinding(DefaultParameterSetName = 'Run')]
param(
    [Parameter(ParameterSetName = 'Install', Mandatory)][switch]$Install,
    [Parameter(ParameterSetName = 'Run', Mandatory)][string]$Ref,
    [Parameter(ParameterSetName = 'Run', Mandatory)][string]$Filter,
    [Parameter(ParameterSetName = 'Run')][switch]$Catalogue,
    # Also allow the real-Windows RDP tests (TestCategory=WindowsRdp), as the workflow's windows_rdp.
    [Parameter(ParameterSetName = 'Run')][switch]$WindowsRdp,
    [Parameter(ParameterSetName = 'Run')][string]$Out
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'infra.ps1')
$fixtureUser = Get-InfraValue 'FIXTURE_USER'
$fixtureHost = Get-InfraValue 'FIXTURE_HOST'
$buildVmUser = Get-InfraValue 'BUILD_VM_USER'
# The build machine's home folder; C:\Users\test on the old build VM.
$buildVmHome = (Get-Infra)['BUILD_VM_HOME']
if (-not $buildVmHome) { $buildVmHome = 'C:\Users\test' }
$buildVmHost = Get-InfraValue 'BUILD_VM_HOST'
$repo = Split-Path $PSScriptRoot
$vm = Join-Path $PSScriptRoot 'vm.ps1'

# The fixture key lives in the main checkout: a git worktree has none of its
# own (`.fixture-host` is untracked), so from a worktree this script used to
# fail with "no fixture key" (the two CI items, Task 2).
$gitCommon = & git -C $repo rev-parse --path-format=absolute --git-common-dir 2>$null
$mainCheckout = if ($LASTEXITCODE -eq 0 -and $gitCommon) { Split-Path (($gitCommon -join '').Trim()) } else { $repo }
$fixture = Join-Path $mainCheckout '.fixture-host'

function Invoke-Vm([string]$Command) {
    $lines = & $vm $Command
    if ($LASTEXITCODE -ne 0) { throw "on the VM: $($lines -join ' / ')" }
    return $lines
}

function ConvertTo-Base64([string]$Text) { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Text)) }

if ($Install) {
    # Too long for a command line: copy the files through the container instead.
    # infra.ps1 and run.ps1 go first: the gate and focus scripts dot-source both from their own folder.
    $key = Join-Path $fixture 'id_ed25519'
    $known = Join-Path $fixture 'known_hosts'
    $sshArgs = @('-i', $key, '-o', 'IdentitiesOnly=yes', '-o', "UserKnownHostsFile=$known", '-o', 'BatchMode=yes')
    foreach ($pair in @(@('infra.ps1', 'infra.ps1'), @('vm-run.ps1', 'run.ps1'), @('vm-bootstrap.ps1', 'gate.ps1'), @('vm-focus.ps1', 'focus.ps1'), @('vm-probe.ps1', 'probe.ps1'))) {
        $source, $target = $pair
        & scp.exe @sshArgs (Join-Path $PSScriptRoot $source) "$fixtureUser@${fixtureHost}:/tmp/shh-$target"
        if ($LASTEXITCODE -ne 0) { throw "copying $source to the container failed ($LASTEXITCODE)" }
        $vmTarget = "$buildVmUser@${buildVmHost}:" + ($buildVmHome -replace '\\', '/') + "/$target"
        & ssh.exe @sshArgs "$fixtureUser@$fixtureHost" "chmod 644 /tmp/shh-$target; u=`$(stat -c %U /var/lib/forgejo-runner); sudo -u `$u -H scp -q /tmp/shh-$target $vmTarget; rc=`$?; rm -f /tmp/shh-$target; exit `$rc"
        if ($LASTEXITCODE -ne 0) { throw "copying $source to the VM failed ($LASTEXITCODE)" }
    }
    Invoke-Vm @"
if (-not (Get-ScheduledTask -TaskName shh-focus -ErrorAction SilentlyContinue)) {
    `$gate = Get-ScheduledTask -TaskName shh-gate
    `$action = New-ScheduledTaskAction -Execute `$gate.Actions[0].Execute -Argument '-NoProfile -ExecutionPolicy Bypass -File $buildVmHome\focus.ps1' -WorkingDirectory '$buildVmHome\repos\shh'
    `$principal = New-ScheduledTaskPrincipal -UserId $buildVmUser -LogonType Interactive -RunLevel Limited
    `$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 90) -MultipleInstances IgnoreNew
    Register-ScheduledTask -TaskName shh-focus -Action `$action -Principal `$principal -Settings `$settings | Out-Null
}
# An existing task keeps its settings: its limit must still cover a run that
# waited 20 minutes for the fixture lock (the gate's task gets the same).
foreach (`$name in 'shh-focus', 'shh-gate') {
    `$task = Get-ScheduledTask -TaskName `$name
    `$task.Settings.ExecutionTimeLimit = 'PT90M'
    Set-ScheduledTask -InputObject `$task | Out-Null
}
"shh-focus: " + (Get-ScheduledTask -TaskName shh-focus).State + ", limits 90 min"
"@
    return
}

$busy = Invoke-Vm "(Get-ScheduledTask -TaskName shh-gate).State; (Get-ScheduledTask -TaskName shh-focus).State"
if ($busy -contains 'Running') { throw "the build VM is busy (shh-gate or shh-focus is running): $($busy -join ', ')" }

$id = 'f' + (Get-Date -Format 'yyyyMMddHHmmss')
$request = ConvertTo-Base64 (@{ id = $id; ref = $Ref; filter = $Filter; catalogue = [bool]$Catalogue; windowsRdp = [bool]$WindowsRdp } | ConvertTo-Json -Compress)
Invoke-Vm "[IO.File]::WriteAllBytes('$buildVmHome\focus-request.json', [Convert]::FromBase64String('$request')); Start-ScheduledTask -TaskName shh-focus" | Out-Null
Write-Host "focus $id started on the build VM: $Ref, $Filter"

$statusPath = "$buildVmHome\repos\shh\artifacts\focus.status"
$deadline = (Get-Date).AddMinutes(50)
$last = ''
do {
    Start-Sleep -Seconds 30
    $last = (Invoke-Vm "if (Test-Path '$statusPath') { Get-Content '$statusPath' -Tail 1 }") -join ''
    if ($last -notmatch "^$id ") { $last = '' }
} until ($last -match "^$id focus done" -or (Get-Date) -gt $deadline)
if ($last -notmatch "^$id focus done") { throw "no verdict for $id after 50 minutes (last: '$last')" }

if (-not $Out) {
    $Out = Join-Path $repo "artifacts\focus-$id"
    # Made first: a fresh worktree has no artifacts folder to look through.
    New-Item -ItemType Directory -Force $Out | Out-Null
    # The newest ten stay, this one included; a folder given with -Out is left alone.
    Get-ChildItem (Join-Path $repo 'artifacts') -Directory -Filter 'focus-f*' |
        Where-Object Name -match '^focus-f\d{14}$' | Sort-Object Name -Descending | Select-Object -Skip 10 |
        Remove-Item -Recurse -Force -ErrorAction Continue
}
New-Item -ItemType Directory -Force $Out | Out-Null
$zip = "$buildVmHome\repos\shh\artifacts\focus-$id.zip"
$bytes = (Invoke-Vm "if (Test-Path '$zip') { [Convert]::ToBase64String([IO.File]::ReadAllBytes('$zip')) }") -join ''
if ($bytes) {
    $local = Join-Path $Out "focus-$id.zip"
    [IO.File]::WriteAllBytes($local, [Convert]::FromBase64String($bytes))
    Expand-Archive $local -DestinationPath $Out -Force
}

$log = Join-Path $Out 'focus.log'
if (Test-Path $log) {
    Get-Content $log | Where-Object { $_ -match '^\s*(Passed|Failed)!|^Test Run (Successful|Failed|Aborted)|^\s*(Total tests|Passed|Failed|Skipped):|^\s+Failed |Error Message|^phase timings' } | ForEach-Object { Write-Host $_ }
}
Write-Host $last
Write-Host "results: $Out"
if ($last -notmatch ' green$') { exit 1 }
