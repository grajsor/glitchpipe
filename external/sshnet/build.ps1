#!/usr/bin/env pwsh
# external/sshnet/build.ps1 - build SSH.NET with fkshh.patch (Kerberos through
# gssapi-with-mic, agent and X11 forwarding) into external/sshnet/packages, which nuget.config uses as
# the only source for SSH.NET. Idempotent: does nothing when the package is there.
#
# The source is upstream's 2026.0.1 tag, fetched by commit so it cannot move.
# Changing fkshh.patch means a new $Version (here, in version.json inside the
# patch and in Ssh.App.csproj): NuGet caches a package by id and version.
# The cache is purged on the paths that pack, and in CI when it holds another
# checkout's build of this version; a matching stamp otherwise returns without
# asking NuGet where its cache is.
#
# The package is the same, byte for byte, on every machine and in every folder:
# a release's exe has it inside, and its checksum.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Version = '2026.0.1-fkshh.43'
$Commit = 'eaa52dba9555ca1ce57972557277c46733987dc5'   # tag 2026.0.1
$packages = Join-Path $PSScriptRoot 'packages'
$package = Join-Path $packages "SSH.NET.$Version.nupkg"
$stamp = Join-Path $packages "SSH.NET.$Version.patch.sha256"

# The patch's hash with LF endings, so a CRLF checkout gives the same stamp.
function Get-PatchHash {
    $text = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'fkshh.patch'))
    $text = $text.Replace("`r`n", "`n").Replace("`r", "`n")
    $bytes = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text))
    return [Convert]::ToHexString($bytes).ToLowerInvariant()
}

# The words and names in relied-on.txt are still in the source.
function Assert-ReliedOn([string]$Folder) {
    $gone = foreach ($line in Get-Content (Join-Path $PSScriptRoot 'relied-on.txt')) {
        if (-not $line.Trim() -or $line.StartsWith('#')) { continue }
        $file, $text = $line -split ' \| ', 2
        $path = Join-Path $Folder $file
        if (-not (Test-Path -LiteralPath $path) -or -not [IO.File]::ReadAllText($path).Contains($text)) { "  $file no longer has: $text" }
    }
    if ($gone) { throw "SSH.NET changed what the app relies on (relied-on.txt says who): change the app and the list`n$($gone -join "`n")" }
}

$patchHash = Get-PatchHash

# The package is local and gitignored; NuGet's global cache is keyed by id and
# version, so a cached package from an older patch would win even when the
# local nupkg is absent or rebuilt. Purge it when (and only when) we pack.
function Get-GlobalPackages {
    $output = (& dotnet nuget locals global-packages --list) -join "`n"
    $match = [regex]::Match($output, 'global-packages:\s*(.+)')
    if (-not $match.Success) {
        throw "could not read NuGet's global-packages folder from: $($output.Trim())"
    }

    return $match.Groups[1].Value.Trim()
}

function Remove-CachedPackage {
    Write-Verbose "purging NuGet's cached SSH.NET $Version"
    $cached = Join-Path (Get-GlobalPackages) "ssh.net/$Version"
    if (Test-Path $cached) { Remove-Item $cached -Recurse -Force }
}

if (Test-Path $package) {
    if (Test-Path $stamp) {
        if ((Get-Content $stamp -Raw).Trim() -eq $patchHash) {
            # Another checkout of the same user may have packed this version from
            # another patch, and NuGet would take that one. In CI only: elsewhere
            # two checkouts would throw out each other's copy at every build.
            if ($env:SSH_PHASE_STATUS) {
                $cachedHash = Join-Path (Get-GlobalPackages) "ssh.net/$Version/ssh.net.$Version.nupkg.sha512"
                $own = [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData([IO.File]::ReadAllBytes($package)))
                if ((Test-Path $cachedHash) -and (Get-Content $cachedHash -Raw).Trim() -ne $own) {
                    Write-Host "NuGet's cache has another build of SSH.NET ${Version}: removed, this checkout's is used"
                    Remove-CachedPackage
                }
            }
            return
        }
        throw "fkshh.patch changed since SSH.NET.$Version.nupkg was built: give the patch a new version (build.ps1 `$Version, version.json in the patch, Ssh.App.csproj)"
    }

    # A package built before the stamp existed: rebuild it once, so the stamp
    # and the package it names always come from the same patch.
    Write-Host "SSH.NET.$Version.nupkg has no patch stamp: rebuilding it from fkshh.patch"
    Remove-Item -LiteralPath $package -Force
}

Remove-CachedPackage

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
    Assert-ReliedOn (Join-Path (Get-Location).Path 'src\Renci.SshNet')

    # Upstream pins SDK 10.0.x; this repository builds with .NET 11. Its nuget.config
    # names the source "nuget", which the repository's packageSourceMapping does not
    # map (only "nuget.org" and "sshnet-fkshh"), so restore would find no source.
    Remove-Item global.json, nuget.config
    # Git versioning off: the version comes from the patched version.json.
    dotnet pack src\Renci.SshNet -c Release -p:TargetFrameworks=net10.0 `
        -p:NBGV_GitEngine=Disabled -p:PublicRelease=true `
        "-p:PathMap=$((Get-Location).Path)=/_/sshnet" -p:ContinuousIntegrationBuild=true -o $packages
    if ($LASTEXITCODE -ne 0) { throw "dotnet pack of SSH.NET failed ($LASTEXITCODE)" }
}
finally {
    Pop-Location
}
if (-not (Test-Path $package)) {
    throw "SSH.NET.$Version.nupkg was not produced; check version.json in fkshh.patch"
}

# The package is a zip, and only the times in it say when it was packed.
$zip = [IO.Compression.ZipFile]::Open($package, 'Update')
try { foreach ($entry in $zip.Entries) { $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero) } }
finally { $zip.Dispose() }
Set-Content -LiteralPath $stamp -Value $patchHash -Encoding ascii

# Fetched anew by every build; after a failed one it stays, to look into.
try { Remove-Item -LiteralPath $source -Recurse -Force -ErrorAction Stop }
catch { Write-Warning "could not remove $source ($($_.Exception.Message)); it is not needed any more" }
