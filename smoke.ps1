#!/usr/bin/env pwsh
# smoke.ps1 - start the built exe and check the window through UI Automation.
#
#   pwsh -File smoke.ps1
#   pwsh -File smoke.ps1 -Exe src/Ssh.App/bin/Release/net11.0-windows/Ssh.App.exe
#
# Exit code = number of failed checks. No key presses or clicks: the window,
# the connect screen's controls and their accessible names, the new tab pill
# and the status line.
param(
    [string]$Exe = (Join-Path $PSScriptRoot 'artifacts\publish\Ssh.App.exe')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$script:failures = 0

function Pass([string]$message) {
    Write-Host "ok   $message" -ForegroundColor Green
}

function Fail([string]$message) {
    Write-Host "FAIL $message" -ForegroundColor Red
    $script:failures++
}

function Assert-Check([bool]$condition, [string]$message) {
    if ($condition) { Pass $message } else { Fail $message }
}

function Find-ById($root, [string]$id) {
    $condition = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Find-AllById($root, [string]$id) {
    $condition = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Get-Name($element) {
    if ($null -eq $element) { return '' }
    return $element.Current.Name
}

function Get-Text($root, [string]$id) {
    $element = Find-ById $root $id
    if ($null -eq $element) { return $null }
    $pattern = $null
    if ($element.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$pattern)) {
        return $pattern.DocumentRange.GetText(-1)
    }
    return $element.Current.Name
}

if (-not (Test-Path -LiteralPath $Exe)) {
    Write-Host "smoke: exe not found: $Exe" -ForegroundColor Red
    exit 1
}

$Exe = (Resolve-Path -LiteralPath $Exe).Path
Write-Host "smoke: $Exe"

# Isolate the smoke run from the user's saved sessions, keys and window state.
$profileDir = Join-Path ([IO.Path]::GetTempPath()) ('ssh-smoke-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $profileDir | Out-Null
$isolated = @{
    SSH_SESSIONS  = Join-Path $profileDir 'sessions.json'
    SSH_SETTINGS  = Join-Path $profileDir 'settings.json'
    SSH_RECENT    = Join-Path $profileDir 'recent.json'
    SSH_KNOWN_HOSTS = Join-Path $profileDir 'known_hosts'
    SSH_KEY_DIR   = Join-Path $profileDir 'keys'
    SSH_CONFIG    = Join-Path $profileDir 'config'
    SSH_WINDOW    = Join-Path $profileDir 'window.json'
}
$before = @{}
foreach ($name in $isolated.Keys) {
    $before[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    [Environment]::SetEnvironmentVariable($name, $isolated[$name], 'Process')
}

$process = Start-Process -FilePath $Exe -PassThru
try {
    $window = $null
    for ($i = 0; $i -lt 120; $i++) {
        Start-Sleep -Milliseconds 250
        $process.Refresh()
        if ($process.HasExited) { break }
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) { break }
    }

    if ($process.HasExited) {
        Fail "app exited before showing a window (exit code $($process.ExitCode))"
        exit $script:failures
    }

    if ($process.MainWindowHandle -eq [IntPtr]::Zero) {
        Fail 'no main window appeared within 30 s'
        exit $script:failures
    }

    $root = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
    Assert-Check ($root.Current.Name -eq 'ssh') "window name is 'ssh' (was '$($root.Current.Name)')"

    $version = Get-Text $root 'AppVersion'
    Assert-Check ($version -match '^(v\d{6}\.\d+|dev( [0-9a-f]{7})?)$') "app version is '$version'"

    $target = Find-ById $root 'TargetField'
    Assert-Check ($null -ne $target) 'host field exists'
    Assert-Check ((Get-Name $target) -eq 'Host') "host field name is 'Host' (was '$(Get-Name $target)')"

    $auth = Find-ById $root 'AuthCombo'
    Assert-Check ($null -ne $auth) 'auth combo exists'
    Assert-Check ((Get-Name $auth) -eq 'Authentication') "auth combo name is 'Authentication' (was '$(Get-Name $auth)')"
    if ($null -ne $auth) {
        $authValue = ''
        try {
            $selection = $auth.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
            if ($selection.Length -gt 0) { $authValue = $selection[0].Current.Name }
        }
        catch {
            $authValue = ''
        }
        Assert-Check ($authValue -eq 'key') "auth combo shows 'key' (was '$authValue')"
    }

    $key = Find-ById $root 'KeyPathField'
    Assert-Check ($null -ne $key) 'key path field exists'
    Assert-Check ((Get-Name $key) -eq 'Key path') "key path field name is 'Key path' (was '$(Get-Name $key)')"

    $connect = Find-ById $root 'ConnectButton'
    Assert-Check ($null -ne $connect) 'connect button exists'
    Assert-Check ((Get-Name $connect) -eq 'Connect') "connect button name is 'Connect' (was '$(Get-Name $connect)')"

    $newTab = Find-ById $root 'NewTabButton'
    Assert-Check ($null -ne $newTab) 'new-tab button exists'
    Assert-Check ((Get-Name $newTab) -eq 'New tab') "new-tab name is 'New tab' (was '$(Get-Name $newTab)')"

    $pills = @(Find-AllById $root 'TabPill')
    Assert-Check ($pills.Count -eq 1) "exactly one tab pill at startup (was $($pills.Count))"
    if ($pills.Count -ge 1) {
        Assert-Check ((Get-Name $pills[0]) -eq 'new tab') "tab pill is 'new tab' (was '$(Get-Name $pills[0])')"
    }

    # A tab that is not connected shows the connect screen, not the terminal.
    $title = Get-Text $root 'FormTitle'
    Assert-Check ($title -eq 'new connection') "connect screen title is 'new connection' (was '$title')"

    $status = Get-Text $root 'StatusLine'
    Assert-Check ($status -eq 'not connected') "status line is 'not connected' (was '$status')"

    Assert-Check ($null -ne (Find-ById $root 'MessageLine')) 'message line exists'

    foreach ($id in @('MinimizeButton', 'MaximizeButton', 'CloseButton')) {
        $button = Find-ById $root $id
        Assert-Check ($null -ne $button) "$id exists"
    }

    # Close through the window pattern; no connected tabs, so no prompt.
    $windowPattern = $root.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    $windowPattern.Close()
    $exited = $process.WaitForExit(15000)
    Assert-Check $exited 'window closed and the process exited'
}
finally {
    if (-not $process.HasExited) {
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
    }

    foreach ($name in $isolated.Keys) {
        [Environment]::SetEnvironmentVariable($name, $before[$name], 'Process')
    }

    Remove-Item -LiteralPath $profileDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
if ($script:failures -eq 0) {
    Write-Host 'smoke: all checks passed' -ForegroundColor Green
}
else {
    Write-Host "smoke: $($script:failures) check(s) failed" -ForegroundColor Red
}

exit $script:failures
