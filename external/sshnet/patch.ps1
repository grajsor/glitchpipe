#!/usr/bin/env pwsh
# external/sshnet/patch.ps1 - write fkshh.patch from the branch that holds our changes to SSH.NET as commits, one for
# each purpose: `fkshh` in the repository `sshnet` beside this one on the same server (TOOLING.md, "Changing SSH.NET").
# The patch is never edited by hand.
#
#   .\external\sshnet\patch.ps1                   # from the pushed branch
#   .\external\sshnet\patch.ps1 -From ..\sshnet   # from a clone, before it is pushed
#   .\external\sshnet\patch.ps1 -Try develop      # writes no patch: which commits conflict on that branch or tag of upstream
[CmdletBinding()]
param([string]$From, [string]$Try)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Commit = [regex]::Match((Get-Content (Join-Path $PSScriptRoot 'build.ps1') -Raw), "\`$Commit = '([0-9a-f]{40})'").Groups[1].Value
if (-not $Commit) { throw 'no $Commit in external/sshnet/build.ps1' }
if (-not $From) {
    $origin = "$(git -C $PSScriptRoot remote get-url origin)"
    if ($origin -notmatch '[/:](glitchpipe|shh)(\.git)?/?$') { throw "origin ($origin) is not the glitchpipe repository: name the clone of sshnet with -From" }
    $From = $origin -replace '(glitchpipe|shh)(\.git)?/?$', 'sshnet.git'
}
elseif (Test-Path $From) { $From = (Resolve-Path $From).Path }

# A bare copy to work in; nothing in it is of any worth.
$copy = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\artifacts\sshnet-fork.git'))
if (-not (Test-Path $copy)) { git init -q --bare $copy }
function Invoke-Git {
    $said = git -C $copy -c user.name=patch -c user.email=patch@localhost @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args[0]) failed ($LASTEXITCODE)" }
    return $said
}

Invoke-Git fetch -q --no-tags $From '+refs/heads/fkshh:refs/heads/fkshh'
git -C $copy merge-base --is-ancestor $Commit fkshh
if ($LASTEXITCODE -ne 0) { throw "the branch fkshh in $From is not built on $Commit, the one in build.ps1" }

if (-not $Try) {
    $patch = Join-Path $PSScriptRoot 'fkshh.patch'
    # What names the method in a hunk's first line comes from the branch's .gitattributes, which a bare copy does not read.
    Invoke-Git --attr-source=fkshh -c core.abbrev=7 diff "--output=$patch" $Commit fkshh
    Write-Host "fkshh.patch written from $(Invoke-Git rev-parse --short fkshh), $(@(Invoke-Git rev-list "$Commit..fkshh").Count) commits"
    return
}

# As git rebase would do it, but without a checkout. After a conflict the next commits go on top of what git made of it.
Invoke-Git fetch -q --no-tags https://github.com/sshnet/SSH.NET.git $Try
$onto = Invoke-Git rev-parse FETCH_HEAD
Write-Output "tried on $Try ($(Invoke-Git log -1 --format='%h, %as' $onto)), $(Invoke-Git rev-list --count "$Commit..$onto") commits after ours"
foreach ($change in Invoke-Git rev-list --reverse "$Commit..fkshh") {
    $said = @(git -C $copy merge-tree --write-tree --name-only --no-messages "--merge-base=$change^" $onto $change)
    if ($LASTEXITCODE -gt 1) { throw "git merge-tree failed ($LASTEXITCODE)" }
    $files = @($said | Select-Object -Skip 1 | Where-Object { $_ -and $_ -ne 'version.json' } | Split-Path -Leaf)
    if ($files) { Write-Output "conflict: $(Invoke-Git log -1 --format=%s $change) ($($files -join ', '))" }
    $onto = Invoke-Git commit-tree $said[0] -p $onto -m tried
}
