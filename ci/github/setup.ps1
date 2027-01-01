#!/usr/bin/env pwsh
# setup.ps1 - one of GitHub's machines, made ready for the tests: the app is
# built while Linux starts, and the desktop gets what the window tests need.
[CmdletBinding()]
param([switch]$KeepImage)

$logName = 'setup.txt'
. (Join-Path $PSScriptRoot 'common.ps1')
Set-Location $repo
$clock = [Diagnostics.Stopwatch]::StartNew()

$arguments = @('-NoProfile', '-File', "`"$PSScriptRoot\linux.ps1`"") + $(if ($KeepImage) { '-KeepImage' })
$linux = Start-Process pwsh -ArgumentList $arguments -NoNewWindow -PassThru `
    -RedirectStandardOutput "$out\linux-console.txt" -RedirectStandardError "$out\linux-errors.txt"
$null = $linux.Handle # or its exit code is lost
try {
    Invoke-Timed 'sshnet' { pwsh -NoProfile -File external/sshnet/build.ps1 }
    # The code checks take a third of the build. The job "code checks" in tests.yml runs them, for all places.
    $env:RunAnalyzers = 'false'
    Invoke-Timed 'build' { dotnet build ssh.slnx -c Release }
    Invoke-Timed 'publish' { pwsh -NoProfile -File build.ps1 -NoTest -NoUpdateCheck }
}
finally {
    if (-not $linux.WaitForExit(900000)) { $linux.Kill($true); Say 'linux: not ready after 15 minutes' }
    foreach ($log in 'linux.txt', 'linux-errors.txt') { Get-Content "$out\$log" -ErrorAction SilentlyContinue | ForEach-Object { Say "  $_" } }
    Copy-ServerLogs
}
if ($linux.ExitCode -ne 0) {
    Get-Content "$out\linux-console.txt" -Tail 30 | Write-Host
    throw "linux.ps1 ended with $($linux.ExitCode)"
}
foreach ($port in 2222, 2223, 2224, 2225, 3390) {
    $client = [Net.Sockets.TcpClient]::new()
    try { $open = $client.ConnectAsync('127.0.0.1', $port).Wait(3000) }
    catch { $open = $false }
    finally { $client.Dispose() }
    if (-not $open) { throw "the test server does not answer on port $port" }
}

# Explorer has an administrator's rights here, and Windows lets no program drop
# files onto one with more rights. build.ps1 gives the exe an ordinary user's.
icacls GlitchPipe.exe /setintegritylevel High | Out-Host
if ($LASTEXITCODE -ne 0) { throw "icacls ended with $LASTEXITCODE" }

# The desktop starts at 1024 x 768, which is too small for a test's window.
$answer = [GitHubDesktop]::Resize(1920, 1080)
Start-Sleep 2
Say "screen: $([GitHubDesktop]::Size())"
if ([GitHubDesktop]::Size() -ne '1920 x 1080') { throw "the screen did not change ($answer)" }

# GitHub's console and WSL's welcome come in front of the app otherwise.
foreach ($other in Get-Process WindowsTerminal, wslsettings -ErrorAction Ignore | Where-Object { $_.MainWindowHandle -ne 0 }) {
    [GitHubDesktop]::Minimize($other.MainWindowHandle)
    Say "minimized: $($other.ProcessName)"
}
Say ('ready after {0:0} s' -f $clock.Elapsed.TotalSeconds)
exit 0
