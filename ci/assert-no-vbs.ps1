#!/usr/bin/env pwsh
# assert-no-vbs.ps1 - throws when virtualization-based security runs on this
# machine. The build VM is a KVM guest: with VBS on, Windows runs as a guest of
# its own hypervisor inside it, and every test got about 3.5 times slower (the
# 2026-12-01 update turned it on; nightly run 57 ran out of time at 126 of 184).
# A gate or focus run on such a VM measures the VM, not the app. To turn it off
# (TOOLING.md "The build VM"), elevated, then reboot:
#   reg add "HKLM\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity" /v Enabled /t REG_DWORD /d 0 /f
#   reg add "HKLM\SYSTEM\CurrentControlSet\Control\DeviceGuard" /v EnableVirtualizationBasedSecurity /t REG_DWORD /d 0 /f
#   reg add "HKLM\SYSTEM\CurrentControlSet\Control\Lsa" /v LsaCfgFlags /t REG_DWORD /d 0 /f
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
# Only a virtual machine pays that price: on real hardware (the build laptop,
# 2026-12-15) VBS runs beside Windows, not as a hypervisor nested inside one.
$system = Get-CimInstance Win32_ComputerSystem -ErrorAction SilentlyContinue
$virtual = $null -ne $system -and "$($system.Manufacturer) $($system.Model)" -match 'QEMU|KVM|Virtual Machine|VMware|VirtualBox|Xen'
if (-not $virtual) {
    return
}

$guard = Get-CimInstance -Namespace root\Microsoft\Windows\DeviceGuard -ClassName Win32_DeviceGuard -ErrorAction SilentlyContinue
if ($null -eq $guard) {
    # No Device Guard provider: nothing can be running.
    return
}

# 2 = running; 1 = enabled but not running (no reboot yet), which is harmless now.
if ($guard.VirtualizationBasedSecurityStatus -eq 2) {
    $services = @($guard.SecurityServicesRunning | Where-Object { $_ -ne 0 }) -join ','
    throw "virtualization-based security is running on this VM (services: $services); tests run about 3.5x slower under it. Turn it off and reboot: ci\assert-no-vbs.ps1 has the commands."
}
