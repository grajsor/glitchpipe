#!/usr/bin/env pwsh
# cleanup-worktrees.ps1 - drops .worktrees/<branch> worktrees whose branch has
# landed, and the branch with it. A worktree is removed only when its tree is
# clean (no modified, staged or non-ignored untracked paths) and its branch is
# merged into -Base; everything else is kept and named with the reason, so
# unmerged or dirty work is never lost. A new branch with nothing committed on
# it is kept too: somebody may have just started on it. Run it from the main
# checkout once a branch is merged:
#   pwsh -NoProfile -File .\ci\cleanup-worktrees.ps1
# -WhatIf prints the plan instead of doing it, -Base tests a different ref, and
# -KeepBranches removes the worktree but leaves its merged branch. Exit 1 means
# a worktree or branch could not be removed; kept worktrees are not an error.
#
# Why this exists: rounds run in .worktrees/<branch> (see the machine-level
# AGENTS.md), and build.ps1 roots artifacts/ at $PSScriptRoot, so every round
# leaves its own build output behind. By 2026-12-07 sixteen worktrees held
# 24 GB - two of them 9.7 GB, nearly all of it their own artifacts/ - because
# nothing removed a worktree when its branch merged.
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$Base = 'origin/master',
    [switch]$KeepBranches
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    & git rev-parse --verify --quiet $Base 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "base ref '$Base' does not exist; name the ref to test against with -Base"
    }
    $baseSha = (& git rev-parse $Base).Trim()
    $repoGit = (& git rev-parse --show-toplevel).Trim()
    $currentBranch = (& git rev-parse --abbrev-ref HEAD).Trim()

    # Stale admin entries for directories that are already gone.
    & git worktree prune 2>&1 | Out-Null

    # Parse `git worktree list --porcelain`: blocks of key/value lines.
    $entries = [System.Collections.Generic.List[object]]::new()
    $cur = $null
    foreach ($line in @(& git worktree list --porcelain)) {
        if ([string]::IsNullOrWhiteSpace($line)) {
            if ($null -ne $cur) { $entries.Add($cur); $cur = $null }
            continue
        }
        $key, $value = $line -split ' ', 2
        if ($key -eq 'worktree') {
            if ($null -ne $cur) { $entries.Add($cur) }
            $cur = [pscustomobject]@{ Path = $value; Head = $null; Branch = $null; Detached = $false; Locked = $false }
        }
        elseif ($null -ne $cur) {
            switch ($key) {
                'HEAD' { $cur.Head = $value }
                'branch' { $cur.Branch = $value -replace '^refs/heads/', '' }
                'detached' { $cur.Detached = $true }
                'locked' { $cur.Locked = $true }
            }
        }
    }
    if ($null -ne $cur) { $entries.Add($cur) }

    if ($entries.Count -le 1) {
        Write-Host 'no worktrees to clean'
        return
    }

    $removed = 0
    $planned = 0
    $kept = 0
    $failed = 0
    foreach ($wt in $entries | Select-Object -Skip 1) {
        $display = $wt.Path
        if ($display.StartsWith($repoGit + '/', [StringComparison]::OrdinalIgnoreCase)) {
            $display = $display.Substring($repoGit.Length + 1)
        }

        if ($wt.Locked) {
            Write-Host "keep     $display  (locked)"
            $kept++
            continue
        }
        if ($wt.Detached -or [string]::IsNullOrEmpty($wt.Branch)) {
            Write-Host "keep     $display  (detached HEAD)"
            $kept++
            continue
        }
        if ($wt.Branch -eq $currentBranch) {
            Write-Host "keep     $display  (branch is checked out here)"
            $kept++
            continue
        }

        $status = @(& git -C $wt.Path status --porcelain)
        if ($status.Count -gt 0) {
            Write-Host "keep     $display  ($($status.Count) uncommitted path(s))"
            $kept++
            continue
        }

        & git merge-base --is-ancestor $wt.Head $baseSha 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) {
            $ahead = (& git rev-list --count "$baseSha..$($wt.Head)").Trim()
            Write-Host "keep     $display  ($ahead commit(s) not in $Base)"
            $kept++
            continue
        }

        # A new branch stands on one of $Base's own commits, so it looks merged: its
        # log has the one line that made it. So has the log of a merged branch that
        # was only checked out here, but its tip came in through a merge.
        if (@(& git reflog show $wt.Branch -- 2>$null).Count -eq 1 -and
            (& git rev-list --first-parent $baseSha) -contains $wt.Head) {
            Write-Host "keep     $display  (nothing committed on it yet)"
            $kept++
            continue
        }

        if (-not $PSCmdlet.ShouldProcess($display, "remove worktree and branch '$($wt.Branch)'")) {
            $planned++
            continue
        }

        # A WSL fixture started from this worktree holds files in it (configs,
        # the KDC's database, logs): stop it first, or the removal fails on them.
        $down = Join-Path $wt.Path 'tests\sshd\down.sh'
        if ((Test-Path -LiteralPath $down) -and
            (Get-ChildItem -LiteralPath (Join-Path $wt.Path 'tests\sshd\out') -Filter '*.pid' -ErrorAction SilentlyContinue) -and
            (Get-Command wsl.exe -ErrorAction SilentlyContinue)) {
            & wsl.exe --cd $wt.Path -e bash tests/sshd/down.sh 2>&1 | Out-Null
        }

        & git worktree remove $wt.Path 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) {
            # Git deletes what it can, fails on a file in use, and may still drop
            # its record of the worktree: word the warning from what is left.
            $wanted = ($wt.Path -replace '\\', '/').TrimEnd('/')
            $listed = @(& git worktree list --porcelain) | Where-Object {
                $_ -like 'worktree *' -and
                [string]::Equals((($_.Substring(9)) -replace '\\', '/').TrimEnd('/'), $wanted, [StringComparison]::OrdinalIgnoreCase)
            }
            if (-not (Test-Path -LiteralPath $wt.Path)) {
                Write-Warning "removed  $display  (git reported an error; branch $($wt.Branch) kept)"
            }
            elseif ($listed) {
                Write-Warning "could not remove worktree $display; left in place"
            }
            else {
                Write-Warning "partly removed $display`: something in it is in use, and it is no longer a git worktree; delete the folder by hand once that is closed"
            }
            $failed++
            continue
        }
        $removed++

        if ($KeepBranches) {
            Write-Host "removed  $display  (branch $($wt.Branch) kept)"
            continue
        }
        # The branch is an ancestor of $Base (checked above), so -D loses nothing.
        & git branch -D $wt.Branch 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "removed $display but could not delete branch $($wt.Branch)"
            $failed++
            continue
        }
        Write-Host "removed  $display  (branch $($wt.Branch))"
    }

    $notes = @()
    if ($removed -gt 0) {
        $suffix = if ($KeepBranches) { ', branches kept' } else { '' }
        $notes += "removed $removed worktree(s)$suffix"
    }
    if ($planned -gt 0) { $notes += "would remove $planned worktree(s)" }
    $notes += "kept $kept"
    Write-Host ''
    Write-Host ($notes -join '; ')

    if ($failed -gt 0) { exit 1 }
}
finally {
    Pop-Location
}
