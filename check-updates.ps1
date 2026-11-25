#!/usr/bin/env pwsh
# check-updates.ps1 - what has moved since the pins in this repo were chosen.
#
# Read-only: it restores the solution (into obj/) and queries the network, and
# writes nothing else. Reports a newer .NET SDK, a newer WindowsDesktop (WPF)
# runtime pack, outdated NuGet packages, a stable BenchmarkDotNet, and the state
# of dotnet/wpf#11842 (why IncludeAllContentForSelfExtract is needed).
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
function Unknown([string] $text) { Write-Output "  [unknown] $text" }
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
    Note 'global.json pins the SDK'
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
        # SSH.NET comes from external/sshnet/packages, whose fkshh version always
        # sorts below upstream's plain x.y.z on nuget.org. Not an update.
        $rows = @(($raw -split "`r?`n") | Where-Object {
            $_ -match '^\s*>\s' -and $_ -notmatch '>\s+SSH\.NET\s'
        })
        if ($rows.Count) {
            $rows | ForEach-Object { Note $_.Trim() }
            Want 'update the NuGet packages listed above (pin exact versions; keep the build warning-free)'
        } else {
            Ok 'no package updates (SSH.NET is the local fkshh build and is ignored)'
        }
    }
}
catch {
    Unknown "could not list packages (run .\build.ps1 once so obj/ exists): $($_.Exception.Message)"
}

# --- BenchmarkDotNet --------------------------------------------------------
Heading 'BenchmarkDotNet'
try {
    $pinned = ''
    $where = ''
    $refs = Get-ChildItem $root -Recurse -Filter *.csproj -File |
        Select-String -Pattern 'PackageReference Include="BenchmarkDotNet"\s+Version="([^"]+)"'
    if ($refs) {
        $pinned = $refs[0].Matches[0].Groups[1].Value
        $where = 'csproj'
    } else {
        # No project references it here; TOOLING.md still names the pin it would use.
        $tooling = Join-Path $root 'TOOLING.md'
        if (Test-Path $tooling) {
            $m = [regex]::Match((Get-Content $tooling -Raw), 'BenchmarkDotNet\s+([0-9][0-9A-Za-z.\-]*)')
            if ($m.Success) {
                $pinned = $m.Groups[1].Value
                $where = 'TOOLING.md; no project references it here'
            }
        }
    }

    $versions = (Get-Json 'https://api.nuget.org/v3-flatcontainer/benchmarkdotnet/index.json').versions
    $stable = @(Get-StableVersions $versions)
    $latestStable = if ($stable.Count) { $stable[-1] } else { 'none' }
    $latestAny = $versions[-1]
    Note "latest stable: $latestStable; latest overall: $latestAny"

    if (-not $pinned) {
        Note 'no pin found (no PackageReference and nothing in TOOLING.md)'
    } else {
        Note "pinned $pinned ($where)"
        if ($pinned -notmatch '-') {
            if ($latestStable -ne 'none' -and [version]$latestStable -gt [version]$pinned) {
                Want "BenchmarkDotNet $latestStable is stable and newer than the $pinned pin"
            } else {
                Ok "the $pinned pin is current"
            }
        } else {
            $baseText = ($pinned -split '-')[0]
            $stables = @($stable | Where-Object { [version]$_ -ge [version]$baseText })
            if ($stables.Count) {
                Want "BenchmarkDotNet $($stables[-1]) is stable: drop the $pinned preview"
            } else {
                Ok "still preview-only (no stable at or above $baseText)"
            }
        }
    }
}
catch {
    Unknown "could not check BenchmarkDotNet: $($_.Exception.Message)"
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
    Note 'none - nothing to do'
    if ($Quiet) { Write-Output '  [ok]      dependencies: no updates' }
} else {
    $actions | ForEach-Object { Note "- $_" }
}
