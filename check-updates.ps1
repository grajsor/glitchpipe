#!/usr/bin/env pwsh
# check-updates.ps1 - what has moved since the pins in this repo were chosen.
#
# Read-only: it restores the solution (into obj/) and queries the network, and
# writes nothing else but two copies of upstream's code in artifacts/. Reports a newer .NET SDK, a newer WindowsDesktop (WPF)
# runtime pack, outdated NuGet packages, a newer stable SSH.NET release than
# the base in external/sshnet/build.ps1, which of our SSH.NET commits conflict
# with upstream's development branch (not with -Quiet), a newer stable microsoft/terminal
# release on the line external/terminal is built from, apart from it one of a newer
# line, which files of our patch conflict with its newest preview and its main branch
# (not with -Quiet), a newer PGO profile for
# that release's branch than the one it is linked with, a newer release of a
# package the app ships without naming it (BouncyCastle.Cryptography, through
# SSH.NET), a newer Forgejo runner than ci/runner/install.sh pins, and the
# state of dotnet/wpf#11842 (why IncludeAllContentForSelfExtract is needed).
# A newer release of a workflow action within the major it is pinned to is an
# update too; a newer major is only noted.
#
#   .\check-updates.ps1
#   .\check-updates.ps1 -Quiet   # only updates, or one line saying there are none
#
# build.ps1 runs it (quiet) at the end of every build; -NoUpdateCheck skips that.
param([switch]$Quiet)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = $PSScriptRoot
$actions = [System.Collections.Generic.List[string]]::new()

function Heading([string] $name) {
    if ($Quiet) { return }
    Write-Output ''
    Write-Output $name
    Write-Output ('-' * $name.Length)
}
function Note([string] $text)    { if (-not $Quiet) { Write-Output "  $text" } }
function Ok([string] $text)      { if (-not $Quiet) { Write-Output "  [ok]      $text" } }
function Update([string] $text)  { Write-Output "  [update]  $text" }
$unknowns = 0
function Unknown([string] $text) {
    $script:unknowns++
    Write-Output "  [unknown] $text"
}
function Want([string] $text) {
    $actions.Add($text)
    Update $text
}

function Get-Json([string] $uri) {
    Invoke-RestMethod -Uri $uri -TimeoutSec 20 -Headers @{ 'User-Agent' = 'shh-check-updates' }
}

# NuGet and release feeds carry prereleases; only plain x.y.z take part in
# comparisons, and the result is ordered.
function Get-StableVersions([object[]] $versions) {
    @($versions | Where-Object { "$_" -match '^\d+\.\d+\.\d+$' } | Sort-Object { [version]$_ })
}

if (-not $Quiet) {
    Write-Output "shh update check - $(Get-Date -Format 'yyyy-MM-dd HH:mm')"
    Note "repo $root"
}

$props = Get-Content (Join-Path $root 'Directory.Build.props') -Raw
$m = [regex]::Match($props, '<SshTfm>\s*([^<]+?)\s*</SshTfm>')
if (-not $m.Success) { throw 'SshTfm is not set in Directory.Build.props' }
$tfm = $m.Groups[1].Value
$m = [regex]::Match($tfm, 'net(\d+\.\d+)')
if (-not $m.Success) { throw "cannot read a version band from '$tfm'" }
$band = $m.Groups[1].Value
Note "target $tfm (band $band)"
if (Test-Path (Join-Path $root 'global.json')) {
    Note 'global.json: the newest installed stable SDK of its major version builds'
} else {
    Note 'no global.json: the newest installed SDK builds'
}

# One short probe bounds the cost of an offline build: without it each check
# would wait out its own timeout.
# -UseBasicParsing: Windows PowerShell 5.1 otherwise stops at a security
# prompt about running page scripts, and an unattended build hangs there.
$online = $true
try {
    Invoke-WebRequest -UseBasicParsing -Uri 'https://api.nuget.org/v3/index.json' -Method Head -TimeoutSec 5 | Out-Null
}
catch {
    $online = $false
}
if (-not $online) {
    Unknown 'dependencies: not checked (offline)'
    exit 0
}

# --- .NET SDK -------------------------------------------------------------
Heading ".NET SDK ($band)"
try {
    $installed = @(& dotnet --list-sdks | ForEach-Object { ($_ -split ' ')[0] })
    Note "installed: $($installed -join ', ')"

    $index = Get-Json 'https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/releases-index.json'
    $channel = $index.'releases-index' | Where-Object { $_.'channel-version' -eq $band } | Select-Object -First 1
    if ($null -eq $channel) {
        Unknown "the release metadata has no $band channel"
    } else {
        Note "channel $($channel.'support-phase'), end of support $($channel.'eol-date')"
        $latest = [version]$channel.'latest-sdk'
        $newestInstalled = Get-StableVersions $installed | Select-Object -Last 1
        if ($null -eq $newestInstalled) {
            Unknown "none of the installed SDKs is a stable $band SDK"
        } elseif ($newestInstalled -lt $latest) {
            Want "install .NET SDK $latest (installed: $newestInstalled), then rebuild and republish"
        } else {
            Ok "newest installed SDK $newestInstalled is the latest release ($latest)"
        }
    }
}
catch {
    Unknown "could not read the SDK releases: $($_.Exception.Message)"
}

# --- WPF (WindowsDesktop runtime pack) --------------------------------------
Heading 'WPF (WindowsDesktop runtime pack)'
try {
    $sdkDir = Join-Path (Split-Path (Get-Command dotnet).Source) 'sdk'
    $sdkVersion = (& dotnet --version).Trim()
    $bundled = Join-Path $sdkDir "$sdkVersion\Microsoft.NETCoreSdk.BundledVersions.props"
    if (-not (Test-Path $bundled)) {
        Unknown "cannot read $bundled"
    } else {
        $text = Get-Content $bundled -Raw
        $known = ''
        $blocks = [regex]::Matches($text, '(?s)<KnownFrameworkReference Include="Microsoft.WindowsDesktop.App".*?/>')
        foreach ($block in $blocks) {
            if ($block.Value -match "TargetFramework=`"net$band`"") {
                $known = [regex]::Match($block.Value, 'LatestRuntimeFrameworkVersion="([^"]+)"').Groups[1].Value
                break
            }
        }
        if (-not $known) {
            Unknown "SDK $sdkVersion does not list a WindowsDesktop pack for net$band"
        } else {
            $versions = (Get-Json 'https://api.nuget.org/v3-flatcontainer/microsoft.windowsdesktop.app.runtime.win-x64/index.json').versions
            $stable = @(Get-StableVersions ($versions | Where-Object { $_ -match "^$band\.\d+$" }))
            $newest = if ($stable.Count) { $stable[-1] } else { '' }
            Note "SDK $sdkVersion knows $known (LatestRuntimeFrameworkVersion, net$band)"
            if (-not $newest) {
                Unknown "no stable $band pack on nuget.org"
            } else {
                Note "nuget.org has $newest"
                if ([version]$newest -gt [version]$known) {
                    Want "WindowsDesktop $newest is on nuget.org but SDK $sdkVersion only knows ${known}: install a newer $band SDK, rebuild, republish (self-contained bundles the pack; TargetLatestRuntimePatch=true)"
                } else {
                    Ok "nothing newer than what the SDK bundles; a republish would carry $known"
                }
            }
        }
    }
}
catch {
    Unknown "could not check the runtime pack: $($_.Exception.Message)"
}

# --- NuGet packages --------------------------------------------------------
Heading 'NuGet packages'
try {
    $sln = @(Get-ChildItem $root -Filter *.slnx -File | Select-Object -First 1)
    if (-not $sln.Count) { $sln = @(Get-ChildItem $root -Filter *.sln -File | Select-Object -First 1) }
    if (-not $sln.Count) {
        Unknown 'no solution file to list packages for'
    } else {
        $raw = (& dotnet list $sln[0].FullName package --outdated 2>&1) -join "`n"
        $outdatedExit = $LASTEXITCODE
        # SSH.NET comes from external/sshnet/packages, whose fkshh version sorts
        # below what nuget.org has: not an update.
        $rows = @(($raw -split "`r?`n") | Where-Object {
            $_ -match '^\s*>\s' -and $_ -notmatch '>\s+SSH\.NET\s'
        })
        if ($outdatedExit -ne 0) {
            Unknown "could not check for package updates (exit $outdatedExit)"
        } elseif ($rows.Count) {
            $rows | ForEach-Object { Note $_.Trim() }
            Want 'update the NuGet packages listed above (pin exact versions; keep the build warning-free)'
        } else {
            Ok 'no package updates (SSH.NET is a local fkshh build and is ignored)'
        }

        $vulnerableRaw = (& dotnet list $sln[0].FullName package --vulnerable --include-transitive 2>&1) -join "`n"
        $vulnerableExit = $LASTEXITCODE
        if ($vulnerableExit -ne 0) {
            Unknown "could not check vulnerable packages (exit $vulnerableExit)"
        } else {
            $vulnerable = [System.Collections.Generic.List[string]]::new()
            foreach ($line in ($vulnerableRaw -split "`r?`n")) {
                if ($line -notmatch '^\s*>\s') { continue }
                $parts = ($line.Trim() -replace '^>\s*', '') -split '\s+', 4
                if ($parts.Count -lt 3) { continue }
                $text = "vulnerable package $($parts[0]) $($parts[1]) ($($parts[2]))"
                if ($parts.Count -ge 4) { $text += ": $($parts[3])" }
                $vulnerable.Add($text)
            }

            if ($vulnerable.Count) {
                $vulnerable | ForEach-Object { Want $_ }
            } else {
                Ok 'no vulnerable packages (transitive included)'
            }
        }
    }
}
catch {
    Unknown "could not list packages (run .\build.ps1 once so obj/ exists): $($_.Exception.Message)"
}

# --- SSH.NET (external/sshnet) ---------------------------------------------
# The package is built here from a pinned upstream base plus fkshh.patch, so
# nuget.org's stable versions are the upstream signal, not a package update.
Heading 'SSH.NET (upstream)'
try {
    $script = Join-Path $root 'external\sshnet\build.ps1'
    $m = [regex]::Match((Get-Content $script -Raw), "\`$Version\s*=\s*'([^']+)'")
    if (-not $m.Success) { throw "no `$Version in $script" }
    $pinnedText = $m.Groups[1].Value
    $pinned = [version](($pinnedText -split '-')[0])
    Note "pinned base $pinned (package $pinnedText)"
    $versions = (Get-Json 'https://api.nuget.org/v3-flatcontainer/ssh.net/index.json').versions
    $stable = @(Get-StableVersions $versions)
    if (-not $stable.Count) { throw 'nuget.org has no stable SSH.NET version' }
    $latest = $stable[-1]
    Note "nuget.org has $latest"
    if ([version]$latest -gt $pinned) {
        Want "SSH.NET $latest is out: external\sshnet\patch.ps1 -Try $latest says what conflicts; the move is in TOOLING.md, 'Changing SSH.NET'"
    } else {
        Ok "$pinned is the latest stable release"
    }
}
catch {
    Unknown "could not check SSH.NET: $($_.Exception.Message)"
}
if (-not $Quiet) {
    # What the next release will cost: our commits tried on upstream's development branch.
    try {
        $tried = @(& (Join-Path $root 'external\sshnet\patch.ps1') -Try develop)
        Note $tried[0]
        if ($tried.Count -eq 1) { Ok 'none of our commits conflicts there' } else { $tried | Select-Object -Skip 1 | ForEach-Object { Note $_ } }
    }
    catch {
        Unknown "could not try our SSH.NET commits on upstream's: $($_.Exception.Message)"
    }
}

# --- The terminal control (external/terminal) --------------------------------
# Built here from a pinned microsoft/terminal release and committed. Several lines
# (1.24, 1.25) get releases side by side: one on the pinned line is fixes, security
# ones too, and wanted soon; a newer line is a move of its own. The trial says
# what such a move will cost.
Heading 'Terminal control (microsoft/terminal)'
$try = @('main')
try {
    $script = Join-Path $root 'external\terminal\build.ps1'
    $m = [regex]::Match((Get-Content $script -Raw), "\`$Tag\s*=\s*'v([0-9.]+)'")
    if (-not $m.Success) { throw "no `$Tag in $script" }
    $pinned = [version]$m.Groups[1].Value
    $line = [version]"$($pinned.Major).$($pinned.Minor)"
    Note "pinned v$pinned (external/terminal/build.ps1)"
    $releases = @(Get-Json 'https://api.github.com/repos/microsoft/terminal/releases?per_page=100' | ForEach-Object { $_ } |
        Where-Object { -not $_.draft -and $_.tag_name -match '^v\d+(\.\d+){3}$' } |
        ForEach-Object {
            $version = [version]$_.tag_name.Substring(1)
            [pscustomobject]@{ Version = $version; Line = [version]"$($version.Major).$($version.Minor)"; Preview = $_.prerelease; Date = ([datetime]$_.published_at).ToString('yyyy-MM-dd') }
        } | Sort-Object Version)
    $same = $releases | Where-Object { -not $_.Preview -and $_.Line -eq $line } | Select-Object -Last 1
    $newer = $releases | Where-Object { -not $_.Preview -and $_.Line -gt $line } | Select-Object -Last 1
    $preview = $releases | Where-Object { $_.Preview -and $_.Line -gt $line } | Select-Object -Last 1
    if (-not $same) { throw "no stable release of line $line among the newest $($releases.Count)" }
    $how = "set `$Tag/`$Commit in external\terminal\build.ps1 (and `$PgoDatabase/`$PgoSha256 to the newest profile for its branch), run it (Visual Studio C++ UWP tools and SDK 10.0.26100; see TOOLING.md), check fkshh.patch still applies and the suite passes, then commit external\terminal\bin"
    if ($same.Version -gt $pinned) {
        Want "microsoft/terminal v$($same.Version) ($($same.Date)) is out, on our line ${line}: fixes, perhaps for security, so take it soon: $how"
    } else {
        Ok "v$pinned is the newest stable release of line $line"
    }
    if ($newer) {
        Want "microsoft/terminal v$($newer.Version) ($($newer.Date)) starts or continues line $($newer.Line), newer than our ${line}: a move of its own: look at 'What the terminal patch changes in the WPF host' in TOOLING.md first, then $how"
    } else {
        Ok "no stable release of a newer line"
    }
    if ($preview) {
        Note "newest preview: v$($preview.Version) ($($preview.Date))"
        $try = @("refs/tags/v$($preview.Version)") + $try
    }
}
catch {
    Unknown "could not check the terminal control: $($_.Exception.Message)"
}
if (-not $Quiet) {
    try { & (Join-Path $root 'external\terminal\try.ps1') @try | ForEach-Object { Note $_ } }
    catch { Unknown "could not try our terminal patch on upstream's code: $($_.Exception.Message)" }
}

# The PGO profile the control is linked with, from the same feed build.ps1 takes
# it from: versions are x.y.z-<yyMMddHHmm>-release-<x>-<y>, one line per branch.
Heading 'Terminal control PGO profile'
try {
    $script = Get-Content (Join-Path $root 'external\terminal\build.ps1') -Raw
    $tag = [regex]::Match($script, "\`$Tag\s*=\s*'v(\d+)\.(\d+)\.[0-9.]+'")
    $pin = [regex]::Match($script, "\`$PgoDatabase\s*=\s*'([^']+)'")
    if (-not $tag.Success -or -not $pin.Success) { throw 'no $Tag or $PgoDatabase in external\terminal\build.ps1' }
    $pinned = $pin.Groups[1].Value
    $branch = "release-$($tag.Groups[1].Value)-$($tag.Groups[2].Value)"
    Note "pinned $pinned (external/terminal/build.ps1), branch $branch"
    $feed = Get-Json 'https://pkgs.dev.azure.com/shine-oss/terminal/_packaging/TerminalDependencies%40Local/nuget/v3/index.json'
    $flat = ($feed.resources | Where-Object { $_.'@type' -like 'PackageBaseAddress*' } | Select-Object -First 1).'@id'
    if (-not $flat) { throw 'the terminal feed has no package base address' }
    $versions = (Get-Json "${flat}microsoft.internal.windows.terminal.pgodatabase/index.json").versions
    $profiles = @($versions | Where-Object { $_ -match "^\d+\.\d+\.\d+-\d{10}-$branch`$" } | Sort-Object { [long](($_ -split '-')[1]) })
    if (-not $profiles.Count) {
        Unknown "the feed has no profile for $branch"
    } elseif ($profiles[-1] -ne $pinned) {
        Want "PGO profile $($profiles[-1]) is out (pinned $pinned): set `$PgoDatabase and `$PgoSha256 (the .nupkg's) in external\terminal\build.ps1, run it, compare Native_output_throughput before and after, then commit external\terminal\bin"
    } else {
        Ok "$pinned is the newest profile for $branch"
    }
}
catch {
    Unknown "could not check the PGO profile: $($_.Exception.Message)"
}

# --- Packages the app ships without naming them -----------------------------
# 'dotnet list --outdated' above shows only the packages a project names. The
# exe also carries what those bring along (SSH.NET's BouncyCastle.Cryptography),
# resolved at the lowest version SSH.NET accepts, so a newer one is never picked
# up on its own.
Heading 'Shipped transitive packages (Ssh.App)'
try {
    $app = Join-Path $root 'src\Ssh.App\Ssh.App.csproj'
    $raw = (& dotnet list $app package --include-transitive 2>&1) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "dotnet list exit $LASTEXITCODE" }
    $after = ($raw -split 'Transitive Package', 2)
    $shipped = @()
    if ($after.Count -eq 2) {
        $shipped = @(($after[1] -split "`r?`n") | ForEach-Object {
            if ($_ -match '^\s*>\s+(\S+)\s+(\S+)') { [pscustomobject]@{ Id = $Matches[1]; Version = $Matches[2] } }
        })
    }
    if (-not $shipped.Count) {
        Ok 'the app ships no transitive packages'
    }
    foreach ($package in $shipped) {
        $versions = (Get-Json "https://api.nuget.org/v3-flatcontainer/$($package.Id.ToLowerInvariant())/index.json").versions
        $stable = @(Get-StableVersions $versions)
        if (-not $stable.Count -or $package.Version -notmatch '^\d+\.\d+\.\d+$') {
            Unknown "$($package.Id) $($package.Version): no stable version to compare"
        } elseif ([version]$stable[-1] -gt [version]$package.Version) {
            Want "$($package.Id) $($stable[-1]) is out and the app ships $($package.Version): pin it with a PackageReference in Ssh.App.csproj, then run the suite"
        } else {
            Ok "$($package.Id) $($package.Version) is the latest stable release"
        }
    }
}
catch {
    Unknown "could not check the shipped transitive packages: $($_.Exception.Message)"
}

# --- The Forgejo runner (ci/runner/install.sh) ------------------------------
# The newest release by version, not by date: an older line still gets
# releases, so the API's "latest" can be a lower version than the pin.
Heading 'Forgejo runner (CI)'
try {
    $script = Join-Path $root 'ci\runner\install.sh'
    $m = [regex]::Match((Get-Content $script -Raw), '(?m)^VERSION=([0-9.]+)\s*$')
    if (-not $m.Success) { throw "no VERSION in $script" }
    $pinned = [version]$m.Groups[1].Value
    Note "pinned $pinned (ci/runner/install.sh)"
    $releases = Get-Json 'https://code.forgejo.org/api/v1/repos/forgejo/runner/releases?limit=50'
    $stable = @(Get-StableVersions @($releases | Where-Object { -not $_.prerelease -and -not $_.draft } |
        ForEach-Object { $_.tag_name -replace '^v', '' }))
    if (-not $stable.Count) { throw 'code.forgejo.org lists no stable runner release' }
    $latest = [version]$stable[-1]
    Note "newest stable $latest"
    if ($latest -gt $pinned) {
        Want "Forgejo runner $latest is out (pinned $pinned): set VERSION and SHA256 (its linux-amd64 file's .sha256) in ci\runner\install.sh and run it on the CI container (TOOLING.md, CI)"
    } else {
        Ok "$pinned is the newest stable release"
    }
}
catch {
    Unknown "could not check the Forgejo runner: $($_.Exception.Message)"
}

# --- Workflow actions ---------------------------------------------------------
# Pinned by commit, because a tag can be moved to other code; the comment behind
# the pin names the release. A newer one of that major is an [update]; another
# major is only noted: moving to it is a decision (it has to work there).
Heading 'Workflow actions'
foreach ($place in
    @{ Folder = '.forgejo\workflows'; From = 'code.forgejo.org'; Uses = 'https://code\.forgejo\.org/([^@\s]+)'; Tags = 'https://code.forgejo.org/api/v1/repos/{0}/tags?limit=50' },
    @{ Folder = '.github\workflows'; From = 'github.com'; Uses = '([\w.-]+/[\w.-]+)(?:/[^@\s]+)?'; Tags = 'https://api.github.com/repos/{0}/tags?per_page=100' }) {
    $folder = $place.Folder
    try {
        $uses = @(Get-ChildItem (Join-Path $root $folder) -Filter *.yml -File |
            Select-String -Pattern "uses:\s*$($place.Uses)@(\S+)(?:\s+#\s*(v\d+\.\d+\.\d+))?" |
            ForEach-Object { "$($_.Matches[0].Groups[1].Value)@$($_.Matches[0].Groups[2].Value)@$($_.Matches[0].Groups[3].Value)" } | Sort-Object -Unique)
        if (-not $uses.Count) { Note "no actions from $($place.From) in $folder" }
        foreach ($use in $uses) {
            $name, $pin, $release = $use -split '@', 3
            if ($pin -notmatch '^[0-9a-f]{40}$' -or -not $release) {
                Want "$name is pinned @${pin}: pin it in $folder by its release's 40-digit commit, with '# vX.Y.Z' behind it"
                continue
            }
            # Newest first: the releases of the pinned major that matter are there.
            $commits = @{}
            foreach ($tag in (Get-Json ($place.Tags -f $name))) { $commits[$tag.name] = $tag.commit.sha }
            $majors = @($commits.Keys | ForEach-Object { if ($_ -match '^v(\d+)') { [int]$Matches[1] } } | Sort-Object -Unique)
            $newestMajor = if ($majors.Count) { "v$($majors[-1])" } else { 'unknown' }
            Note "$name pinned $release ($pin); newest major $newestMajor"
            $major = ($release -split '\.')[0]
            $stable = @(Get-StableVersions @($commits.Keys | Where-Object { $_ -like "$major.*" } | ForEach-Object { $_ -replace '^v', '' }))
            if (-not $stable.Count) {
                Unknown "$name has no $major release among its newest tags"
            } elseif ([version]$stable[-1] -gt [version]($release -replace '^v', '')) {
                $latest = "v$($stable[-1])"
                Want "$name $latest is out (pinned $release): see what it changes, then put its commit $($commits[$latest]) and '# $latest' in $folder (every file that uses it)"
            } elseif ($commits[$release] -ne $pin) {
                Want "$name's tag $release names $($commits[$release]), not the pinned ${pin}: the tag was moved or the pin is mistyped; find out which before changing the pin"
            } else {
                Ok "$name $release is the newest $major release"
            }
        }
    }
    catch {
        Unknown "could not list the workflow actions in ${folder}: $($_.Exception.Message)"
    }
}

# --- WPF single-file bug ----------------------------------------------------
Heading 'WPF single-file bug dotnet/wpf#11842'
try {
    $issue = Get-Json 'https://api.github.com/repos/dotnet/wpf/issues/11842'
    $milestone = if ($issue.milestone) { $issue.milestone.title } else { 'none' }
    $updated = ([datetime]$issue.updated_at).ToString('yyyy-MM-dd')
    Note "state $($issue.state); milestone $milestone; updated $updated"
    if ($issue.state -ne 'open') {
        Want "dotnet/wpf#11842 is $($issue.state): revisit IncludeAllContentForSelfExtract in build.ps1, README.md and TOOLING.md"
    } else {
        Ok 'still open; IncludeAllContentForSelfExtract stays'
    }
}
catch {
    Unknown "could not read the issue: $($_.Exception.Message)"
}

# --- Actions ----------------------------------------------------------------
Heading 'Actions'
if ($actions.Count -eq 0) {
    if ($unknowns) {
        Write-Output "  [unknown] dependencies: $unknowns not checked - no updates in the rest"
    } else {
        Note 'none - nothing to do'
        if ($Quiet) { Write-Output '  [ok]      dependencies: no updates' }
    }
} else {
    $actions | ForEach-Object { Note "- $_" }
}
