#!/usr/bin/env pwsh
# external/sshnet/build.ps1 - build SSH.NET with fkshh.patch (Kerberos through
# gssapi-with-mic, agent and X11 forwarding) into external/sshnet/packages, which nuget.config uses as
# the only source for SSH.NET. Idempotent: does nothing when the package is there.
#
# The source is upstream's 2026.0.1 tag, fetched by commit so it cannot move.
# Changing fkshh.patch means a new $Version (here, in version.json inside the
# patch and in Ssh.App.csproj): NuGet caches a package by id and version.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Version = '2026.0.1-fkshh.1'
$Commit = 'eaa52dba9555ca1ce57972557277c46733987dc5'   # tag 2026.0.1
$packages = Join-Path $PSScriptRoot 'packages'
if (Test-Path (Join-Path $packages "SSH.NET.$Version.nupkg")) { return }

$source = Join-Path $PSScriptRoot '..\..\artifacts\sshnet-src'
if (Test-Path $source) { Remove-Item $source -Recurse -Force }
New-Item -ItemType Directory $source | Out-Null
Push-Location $source
try {
    git -c init.defaultBranch=main init -q
    if ($LASTEXITCODE -ne 0) { throw "git init failed ($LASTEXITCODE)" }
    # Upstream's test file names exceed MAX_PATH; only src/ is built.
    git config core.longpaths true
    git config core.autocrlf false
    git fetch -q --depth 1 https://github.com/sshnet/SSH.NET.git $Commit
    if ($LASTEXITCODE -ne 0) { throw "git fetch of SSH.NET $Commit failed ($LASTEXITCODE)" }
    git checkout -q FETCH_HEAD
    if ($LASTEXITCODE -ne 0) { throw "git checkout failed ($LASTEXITCODE)" }
    git apply --whitespace=nowarn (Join-Path $PSScriptRoot 'fkshh.patch')
    if ($LASTEXITCODE -ne 0) { throw "fkshh.patch does not apply ($LASTEXITCODE)" }

    # Upstream pins SDK 10.0.x; this repository builds with .NET 11. Its nuget.config
    # names the source "nuget", which the repository's packageSourceMapping does not
    # map (only "nuget.org" and "sshnet-fkshh"), so restore would find no source.
    Remove-Item global.json, nuget.config
    # Git versioning off: the version comes from the patched version.json.
    dotnet pack src\Renci.SshNet -c Release -p:TargetFrameworks=net10.0 `
        -p:NBGV_GitEngine=Disabled -p:PublicRelease=true -o $packages
    if ($LASTEXITCODE -ne 0) { throw "dotnet pack of SSH.NET failed ($LASTEXITCODE)" }
}
finally {
    Pop-Location
}
if (-not (Test-Path (Join-Path $packages "SSH.NET.$Version.nupkg"))) {
    throw "SSH.NET.$Version.nupkg was not produced; check version.json in fkshh.patch"
}
