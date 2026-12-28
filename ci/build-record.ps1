#!/usr/bin/env pwsh
# build-record.ps1 - writes the text that a release has beside its exe: what the
# exe was built from. build.ps1 calls it right after the publish of a release
# build; ci/runner/gate.sh and ci/publish-release.ps1 attach the file as
# GlitchPipe-<tag>.build.txt when it names the exe they publish.
#
# Releases are public: only versions, commits and hashes go in, each checked for
# its form, so that no machine's or user's name and no path can.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Exe,
    [Parameter(Mandatory)][string]$BuildTime,
    [Parameter(Mandatory)][string]$Out
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot

function Assert-Form([string]$What, [string]$Value, [string]$Form) {
    if ($Value -cnotmatch "^(?:$Form)\z") { throw "no ${What}: '$Value'" }
    return $Value
}
$hex40 = '[0-9a-f]{40}'
$hex64 = '[0-9a-f]{64}'
$number = '[0-9]+\.[0-9]+[0-9A-Za-z.+-]*'

$commit = Assert-Form 'commit' (git -C $root rev-parse HEAD) $hex40
$changed = if (git -C $root status --porcelain --untracked-files=no) { ', with uncommitted changes' } else { '' }
Push-Location $root
try { $sdk = Assert-Form 'SDK version' (dotnet --version) $number } finally { Pop-Location }

# What the publish put into the exe, as its own list of parts says it.
$lists = @(Get-ChildItem (Join-Path $root 'src\Ssh.App\obj\Release\*\win-x64\GlitchPipe.deps.json'))
if ($lists.Count -ne 1) { throw "expected one GlitchPipe.deps.json from the publish, found $($lists.Count)" }
$parts = (Get-Content $lists[0].FullName -Raw | ConvertFrom-Json -AsHashtable).libraries
$runtimes = @()
$packages = @()
$sshNet = ''
foreach ($key in $parts.Keys | Sort-Object) {
    $name, $its = $key -split '/', 2
    switch ($parts[$key].type) {
        'runtimepack' {
            $name = Assert-Form 'runtime name' ($name -replace '^runtimepack\.') '[0-9A-Za-z._-]+'
            $runtimes += "  $name $(Assert-Form 'runtime version' $its $number)"
        }
        'package' {
            $name = Assert-Form 'package name' $name '[0-9A-Za-z._-]+'
            $packages += "  $name $(Assert-Form 'package version' $its $number)"
            if ($name -eq 'SSH.NET') { $sshNet = $its }
        }
    }
}
if ($runtimes.Count -lt 2) { throw 'the list of parts names no .NET and no desktop runtime' }
$patch = Assert-Form 'SSH.NET patch number' ($sshNet -replace '^.*-(?=fkshh\.)') 'fkshh\.[0-9]+'

# external\sshnet\build.ps1 writes the patch's hash beside the package it packed.
$sshNetPatch = Assert-Form 'SSH.NET patch hash' (Get-Content (Join-Path $root "external\sshnet\packages\SSH.NET.$sshNet.patch.sha256") -Raw).Trim() $hex64
$sshNetCommit = Assert-Form 'SSH.NET commit' ([regex]::Match((Get-Content (Join-Path $root 'external\sshnet\build.ps1') -Raw), "\`$Commit = '([0-9a-f]+)'").Groups[1].Value) $hex40
$from = Get-Content (Join-Path $root 'external\terminal\bin\BUILT-FROM') -Raw
$terminalCommit = Assert-Form 'terminal commit' ([regex]::Match($from, '(?m)^([0-9a-f]+)  microsoft/terminal').Groups[1].Value) $hex40
$terminalPatch = Assert-Form 'terminal patch hash' ([regex]::Match($from, '(?m)^([0-9a-f]+)  fkshh\.patch').Groups[1].Value) $hex64

$lines = @(
    "GlitchPipe $(Assert-Form 'version' $Version '[0-9]{6}\.[0-9]+')"
    "build time $(Assert-Form 'build time' $BuildTime '[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9:]{8}Z') (the commit's)"
    "sha256 of the exe: $(Assert-Form 'hash' (Get-FileHash -LiteralPath $Exe -Algorithm SHA256).Hash.ToLowerInvariant() $hex64)"
    "commit $commit$changed"
    ''
    ".NET SDK $sdk"
    '.NET runtimes in the exe:'
    $runtimes
    'packages in the exe:'
    $packages
    ''
    "SSH.NET: https://github.com/sshnet/SSH.NET commit $sshNetCommit"
    "  with external/sshnet/fkshh.patch, $patch (sha256 $sshNetPatch)"
    "terminal control: https://github.com/microsoft/terminal commit $terminalCommit"
    "  with external/terminal/fkshh.patch (sha256 $terminalPatch)"
)
[IO.File]::WriteAllText($Out, ($lines -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
