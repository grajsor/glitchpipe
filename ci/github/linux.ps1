#!/usr/bin/env pwsh
# linux.ps1 - Ubuntu in WSL and the test server in it, on GitHub's machines.
# From the ready-made image when it is there, from scratch otherwise.
# -KeepImage makes that image when there is none.
#
# Never run this on an AMD EPYC 9V45 (machine.yml says why).
[CmdletBinding()]
param([switch]$KeepImage)

$logName = 'linux.txt'
. (Join-Path $PSScriptRoot 'common.ps1')
$name = 'Ubuntu-26.04' # older ones have an sshd that refuses modern.conf
$image = 'C:\wsl-ready\ubuntu.vhdx'
Set-Location $repo

# NAT, and up also while nothing uses it (TOOLING.md).
[IO.File]::WriteAllText("$env:USERPROFILE\.wslconfig",
    "[general]`ninstanceIdleTimeout=-1`n[wsl2]`nnetworkingMode=nat`nvmIdleTimeout=-1`n")
$ready = Test-Path $image
if ($ready) {
    try { Invoke-Timed 'wsl-import' { wsl.exe --import-in-place $name $image } }
    catch {
        # A broken image must not fail every run until somebody clears the cache.
        Say 'the ready-made Ubuntu is no good, so it is made from scratch'
        $ready = $false
        wsl.exe --unregister $name | Out-Host
        Remove-Item $image -Force -ErrorAction Ignore
    }
}
if (-not $ready) {
    Invoke-Timed 'wsl-install' { wsl.exe --install --distribution $name --no-launch }
    Invoke-Timed 'wsl-packages' { wsl.exe --distribution $name -u root -e bash ci/github/ubuntu.sh }
    if ($KeepImage) {
        New-Item -ItemType Directory -Force (Split-Path $image) | Out-Null
        # Ending Ubuntu alone leaves its disk in use by WSL's own machine.
        Invoke-Timed 'wsl-shutdown' { wsl.exe --shutdown }
        # Before up.sh runs: its keys and password must not be in the image.
        Invoke-Timed 'wsl-export' { wsl.exe --export $name $image --format vhd }
    }
    else { Invoke-Timed 'wsl-restart' { wsl.exe --terminate $name } } # /etc/wsl.conf is read at a start
}
Invoke-Timed 'wsl-default' { wsl.exe --set-default $name }
# One program that stays, so that Ubuntu does too.
Start-Process wsl.exe -ArgumentList '-e', 'sleep', 'infinity' -WindowStyle Hidden
Invoke-Timed 'up' { wsl.exe -e bash tests/sshd/up.sh }
exit 0
