#!/usr/bin/env pwsh
# vm.ps1 - runs PowerShell on the build VM from the development machine, the
# way the CI runner does: through the fixture container (the CI box) as the
# runner user, whose key the VM trusts. Prints the command's output.
#
#   .\ci\vm.ps1 '(Get-ScheduledTask -TaskName shh-gate).State'
#
# Needs the container's root key in .fixture-host (TOOLING.md "CI").
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Command)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'infra.ps1')
$fixtureUser = Get-InfraValue 'FIXTURE_USER'
$fixtureHost = Get-InfraValue 'FIXTURE_HOST'
$buildVmUser = Get-InfraValue 'BUILD_VM_USER'
$buildVmHost = Get-InfraValue 'BUILD_VM_HOST'
$repo = Split-Path $PSScriptRoot
# The fixture key lives in the main checkout: a git worktree has no
# .fixture-host of its own (the two CI items, Task 2).
$gitCommon = & git -C $repo rev-parse --path-format=absolute --git-common-dir 2>$null
$mainCheckout = if ($LASTEXITCODE -eq 0 -and $gitCommon) { Split-Path (($gitCommon -join '').Trim()) } else { $repo }
$fixture = Join-Path $mainCheckout '.fixture-host'
$key = Join-Path $fixture 'id_ed25519'
$known = Join-Path $fixture 'known_hosts'
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes("`$ProgressPreference = 'SilentlyContinue'; " + $Command))
$remote = "u=`$(stat -c %U /var/lib/forgejo-runner); sudo -u `$u -H ssh $buildVmUser@$buildVmHost 'powershell -NoProfile -NonInteractive -EncodedCommand $encoded'"
$output = & ssh.exe -i $key -o IdentitiesOnly=yes -o "UserKnownHostsFile=$known" -o BatchMode=yes "$fixtureUser@$fixtureHost" $remote 2>&1
$code = $LASTEXITCODE
# ssh's post-quantum notice and PowerShell's CLIXML progress stream are noise.
$output | ForEach-Object { "$_" } |
    Where-Object { $_ -notmatch 'post-quantum|store now|server may need|^#< CLIXML|^<Objs' }
exit $code
