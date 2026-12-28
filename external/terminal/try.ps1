#!/usr/bin/env pwsh
# external/terminal/try.ps1 - what fkshh.patch would meet on other code of microsoft/terminal.
#
# Builds nothing and changes nothing: it merges the pinned release with the
# patch and the code named, as git would, and prints the files that conflict.
# No conflict says that the text fits, not that it compiles or works. It works in
# artifacts/terminal-upstream.git (some 40 MB; nothing in it is of any worth).
#
#   .\external\terminal\try.ps1                        # upstream's main
#   .\external\terminal\try.ps1 v1.26.3552.0 main      # tags or branches
[CmdletBinding()]
param([Parameter(ValueFromRemainingArguments)][string[]]$Refs = @('main'))
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$commit = [regex]::Match((Get-Content (Join-Path $PSScriptRoot 'build.ps1') -Raw), "\`$Commit = '([0-9a-f]{40})'").Groups[1].Value
if (-not $commit) { throw 'no $Commit in external/terminal/build.ps1' }
$patch = Join-Path $PSScriptRoot 'fkshh.patch'
$copy = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\artifacts\terminal-upstream.git'))
if (-not (Test-Path $copy)) { git init -q --bare $copy }

function Invoke-Git {
    $said = git -C $copy -c credential.helper= -c user.name=try -c user.email=try@localhost @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args[0]) failed ($LASTEXITCODE)" }
    return $said
}

# Only the trees are fetched, and of the files those that a merge looks at.
foreach ($setting in @(('url', 'https://github.com/microsoft/terminal'), ('promisor', 'true'), ('partialclonefilter', 'blob:none'))) {
    Invoke-Git config "remote.origin.$($setting[0])" $setting[1]
}
$fetch = @('fetch', '-q', '--no-tags', '--depth=1', '--filter=blob:none', 'origin')
Invoke-Git @fetch "+${commit}:refs/tried/pin"

# The pinned release with the patch on it, as a commit.
$files = @(Select-String -LiteralPath $patch -Pattern '^diff --git a/\S+ b/(\S+)' | ForEach-Object { $_.Matches[0].Groups[1].Value })
$index = $env:GIT_INDEX_FILE
try {
    $env:GIT_INDEX_FILE = Join-Path $copy 'try-index'
    Invoke-Git read-tree $commit
    # All its files in one request, not one request a file.
    $blobs = @(Invoke-Git ls-tree $commit '--' @files | ForEach-Object { ($_ -split '\s+')[2] })
    Invoke-Git -c fetch.negotiationAlgorithm=noop fetch -q --no-tags --no-write-fetch-head --filter=blob:none origin @blobs
    Invoke-Git apply --cached --whitespace=nowarn $patch
    $ours = Invoke-Git commit-tree (Invoke-Git write-tree) -p $commit -m ours
}
finally { $env:GIT_INDEX_FILE = $index }

foreach ($ref in $Refs) {
    Invoke-Git @fetch "+${ref}:refs/tried/other"
    $other = Invoke-Git rev-parse 'refs/tried/other^{commit}'
    $said = @(git -C $copy -c credential.helper= merge-tree --write-tree --name-only --no-messages "--merge-base=$commit" $other $ours)
    if ($LASTEXITCODE -gt 1) { throw "git merge-tree failed ($LASTEXITCODE)" }
    $conflicts = @($said | Select-Object -Skip 1 | Where-Object { $_ })
    $what = "fkshh.patch on $($ref -replace '^refs/tags/') ($(Invoke-Git log -1 --format='%h, %as' $other))"
    if (-not $conflicts) { "${what}: all $($files.Count) files fit"; continue }
    "${what}: $($conflicts.Count) of $($files.Count) files conflict: $(($conflicts | Split-Path -Leaf) -join ', ')"
}
