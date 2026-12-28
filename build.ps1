#!/usr/bin/env pwsh
# build.ps1 - test, publish, and put GlitchPipe.exe in this folder.
#
#   .\build.ps1              # build, the unit/live tests, then publish .\GlitchPipe.exe
#   .\build.ps1 -NoTest      # publish only
#   .\build.ps1 -NoUpdateCheck     # skip the dependency report at the end
#   .\build.ps1 -ReuseBuild        # CI: keep the build of this same commit from the last run (artifacts\built.txt)
#   .\build.ps1 -Acceptance        # terminal-native, then the release UI tests (opens windows)
#   .\build.ps1 -Acceptance -Full  # all of them, as the nightly's gate runs them
#   .\build.ps1 -Acceptance -Only "<filter>"  # build, publish, start the fixture, then only those tests
#   .\build.ps1 -Acceptance -Full -WindowsRdp  # also the dormant real-Windows RDP tests (needs SSH_WINRDP_HOST)
#
# The terminal-native tests run first alone: their native terminal windows
# disturb the RDP size tests when concurrent. The other unit/live tests overlap
# the acceptance suite; the fixture-stopping tests run last.
# With SSH_FIXTURE_REMOTE=user@host, the fixture phase syncs tests/sshd over
# ssh, runs up.sh there, imports its out/, and sets SSH_TEST_HOST; otherwise
# the fixture is WSL as before. Every test run against the container holds its
# run lock (ci\fixture-lock.ps1).
# The exe is self-contained single-file win-x64 (see TOOLING.md "Publish" for why
# IncludeAllContentForSelfExtract is required on .NET 11 WPF).
#
#   .\build.ps1 -Version 261129.1           # stamp a release tag: Product version 261129.1, file version 26.1129.1;
#                                           # the exe is the same on every machine with this .NET SDK (its SHA-256 is printed)
#   .\build.ps1 -Acceptance -Full -Version 261129.1 -Release   # and, if green, publish it as a Forgejo release
#                                                              # (needs FORGEJO_TOKEN; see TOOLING.md "CI")
[CmdletBinding()]
param(
    [switch]$NoTest,
    [switch]$Acceptance,
    [switch]$Full,
    # With -Acceptance: after the fixture phase, run only the tests this
    # dotnet test filter selects (any category) instead of the suites. A
    # focused run, never a gate (TOOLING.md "Focused runs on the build VM").
    [string]$Only,
    [switch]$NoUpdateCheck,
    [string]$Version,
    [switch]$Release,
    # With -Acceptance -Full: also the real Windows host tests (TestCategory=
    # WindowsRdp, against SSH_WINRDP_HOST). Only the nightly passes it; other
    # gates leave them out, the fixture's xrdp tests covering RDP (TOOLING.md
    # "Windows host tests").
    [switch]$WindowsRdp,
    # The nightly only (ci/vm-gate.ps1, mode nightly): another program's
    # window in front of the UI tests is minimized, never closed. Every other
    # run only logs it: a person may be at that desktop.
    [switch]$ClearForeground,
    # CI on the build VM: when the exe and the test binaries of exactly this
    # commit are still here from the last run (artifacts\built.txt names the
    # commit), skip building and publishing again. Anything else builds as
    # usual. Never with -Version: a release is always built from scratch.
    [switch]$ReuseBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# CI only (it sets SSH_PHASE_STATUS): MSBuild nodes and the compiler server that
# the run before left behind are up to ten times slower on the build laptop when
# a run reuses them (TOOLING.md "CI"). Elsewhere reuse is the faster way.
if ($env:SSH_PHASE_STATUS) {
    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:UseSharedCompilation = 'false'
}

# The real-Windows RDP tests run only when asked for with -WindowsRdp (the
# nightly, or a person on purpose). Without it this run forgets the host, so
# no filter, however broad, reaches them: they skip. The machine's own
# setting is untouched.
if (-not $WindowsRdp) {
    Remove-Item Env:SSH_WINRDP_HOST -ErrorAction SilentlyContinue
}
Set-Location $PSScriptRoot

# A release tag is YYMMDD.N: the date of the build and its number that day.
# Windows version parts stop at 65535, so the file version is YY.MMDD.N.
$versionArgs = @()
if ($Version) {
    $ok = $Version -match '^(\d{2})(\d{2})(\d{2})\.(\d+)$'
    if ($ok) {
        $n = [int64]$Matches[4]
        $date = [datetime]::MinValue
        $ok = $n -ge 1 -and $n -le 65535 -and
            [datetime]::TryParseExact("20$($Matches[1])$($Matches[2])$($Matches[3])", 'yyyyMMdd',
                [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$date)
    }
    if (-not $ok) { throw "bad version '$Version': YYMMDD.N with a real date and N 1-65535" }
    $fileVersion = '{0}.{1}.{2}' -f [int]$Matches[1], [int]($Matches[2] + $Matches[3]), $n
    # Without the last property the SDK appends '+<commit>' to the Product version.
    $versionArgs = @("-p:InformationalVersion=$Version", "-p:FileVersion=$fileVersion",
        "-p:AssemblyVersion=$fileVersion", '-p:IncludeSourceRevisionInInformationalVersion=false')
}

if ($Release) {
    if (-not $Version) { throw '-Release needs -Version <YYMMDD.N>' }
    if (-not $env:FORGEJO_TOKEN) { throw '-Release needs FORGEJO_TOKEN (a token that may write releases)' }
    if ($Only) { throw '-Release never goes with -Only: a focused run is no release' }
    # What is published under the tag's name must be the tag's: that commit,
    # nothing changed, and no new file where the build would take it in.
    $tagCommit = git rev-parse -q --verify "refs/tags/$Version^{commit}" 2>$null
    if (-not $tagCommit -or (git rev-parse HEAD) -ne $tagCommit) { throw "-Release needs the tag $Version checked out" }
    if (@(git status --porcelain --untracked-files=no) + @(git status --porcelain -- src external)) {
        throw "-Release needs a checkout without changes (git status)"
    }
}

# Phase timings, printed at the end. SSH_TRX=1 writes the two dotnet test runs'
# TRX files to artifacts\faster-suite\trx; SSH_TRX=<dir> writes them under <dir>.
$timings = [System.Collections.Generic.List[object]]::new()
$total = [System.Diagnostics.Stopwatch]::StartNew()
$script:target = $null
$script:updateJob = $null
$script:setTestHost = $false

# For CI (ci\vm-gate.ps1, ci\vm-focus.ps1): with SSH_PHASE_STATUS=<file> and
# SSH_PHASE_ID=<run id>, each phase appends a line as it starts and ends, so
# the runner can show the run as stages while it runs:
#   <id> phase start <name>
#   <id> phase done <seconds> <name>      or      <id> phase failed <seconds> <name>
function Write-PhaseStatus([string]$Text) {
    if ($env:SSH_PHASE_STATUS -and $env:SSH_PHASE_ID) {
        "$($env:SSH_PHASE_ID) phase $Text" | Out-File $env:SSH_PHASE_STATUS -Append -Encoding utf8
    }
}

function Invoke-Phase {
    param([string]$Name, [scriptblock]$Body)
    Write-Host ''
    Write-Host "== $Name =="
    Write-PhaseStatus "start $Name"
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $ok = $false
    try {
        & $Body
        $ok = $true
    }
    finally {
        $watch.Stop()
        $timings.Add([pscustomobject]@{ Phase = $Name; Seconds = $watch.Elapsed.TotalSeconds })
        $word = if ($ok) { 'done' } else { 'failed' }
        Write-PhaseStatus ([string]::Format([Globalization.CultureInfo]::InvariantCulture, '{0} {1:0.0} {2}', $word, $watch.Elapsed.TotalSeconds, $Name))
    }
}

function Get-TestArgs {
    param([string]$Label)
    # Every dotnet test run gets a hang limit: a test that has run for 10
    # minutes (none takes one) is ended with a mini dump of its test host and
    # its children, and the run fails naming it, instead of hanging the gate.
    $dir = if (-not $env:SSH_TRX) { Join-Path $PSScriptRoot 'artifacts\test-results' }
        elseif ($env:SSH_TRX -eq '1') { Join-Path $PSScriptRoot 'artifacts\faster-suite\trx' }
        else { $env:SSH_TRX }
    $runDir = Join-Path $dir $Label
    New-Item -ItemType Directory -Force -Path $runDir | Out-Null
    $testArgs = @('--results-directory', $runDir, '--blame-hang-timeout', '10m', '--blame-hang-dump-type', 'mini')
    if ($env:SSH_TRX) { $testArgs += @('--logger', "trx;LogFileName=$Label.trx") }
    # For CI: one line per test with its time ("Passed <name> [12 s]"), so a
    # run's log shows each test as it finishes. Local runs stay quiet.
    if ($env:SSH_TEST_VERBOSE -eq '1') { $testArgs += @('--logger', 'console;verbosity=normal') }
    # A filter that matches no test fails the run; dotnet test alone calls it
    # green. Settings after -- must stay the last arguments.
    $testArgs += @('--', 'RunConfiguration.TreatNoTestsAsError=true')
    return $testArgs
}

# For CI (SSH_TEST_VERBOSE): each test's line says when it finished and how far
# the run is, "13:02:11 [015/075]: Passed <name> [1 s]". The [n s] is the test
# method's own time; the gap between two clock times also holds its setup and
# cleanup (app start, fixture, dispose). Lines that are not a test's pass through.
function Format-TestLine {
    param([int]$Total, [Parameter(ValueFromPipeline)][string]$Line)
    begin {
        $count = 0
        $width = [Math]::Max(3, "$Total".Length)
    }
    process {
        if ($Line -match '^\s+(Passed|Failed|Skipped)\s') {
            $count++
            $of = if ($Total -gt 0) { $Total.ToString("D$width") } else { '?' }
            Write-Host ('{0} [{1}/{2}]: {3}' -f (Get-Date -Format 'HH:mm:ss'), $count.ToString("D$width"), $of, $Line.TrimStart())
        }
        else {
            Write-Host $Line
        }
    }
}

# The tests a filter selects, listed before the run: a filter that selects
# nothing (a typo, a renamed test) must fail the run, and a Name= term that
# matched nothing is named (vetting K-4; Review Focus 2: three names, one typed
# wrong, must not be a green run of the other two).
function Get-ListedTests {
    param([string]$Target, [string]$Filter)
    $listed = dotnet test $Target -c Release --no-build --list-tests --filter $Filter 2>&1
    return @($listed | ForEach-Object { "$_" } | Where-Object { $_ -match '^\s{4}\S' } | ForEach-Object { $_.Trim() })
}

function Assert-FilterSelects {
    param([string]$Target, [string]$Filter, [string]$What)
    $names = @(Get-ListedTests $Target $Filter)
    if ($names.Count -eq 0) {
        throw "${What} selected no test: $Filter"
    }

    # Only a term that is Name= itself, at the start, after | or after (:
    # never the tail of FullyQualifiedName= or ClassName=. --list-tests prints
    # each test's display name, the method name, and a [DataRow] test as
    # "Name (args)": it counts by its base name. A listed name that is fuller
    # than the term ends in ".<term>".
    $terms = @([regex]::Matches($Filter, '(?:^|[|(])\s*Name=([^|&()]+)') | ForEach-Object { $_.Groups[1].Value.Trim() })
    $bases = @($names | ForEach-Object { ($_ -replace '\s*\(.*\)$', '').Trim() })
    $missing = @($terms | Where-Object {
            $term = $_
            -not ($bases | Where-Object { $_ -eq $term -or $_.EndsWith(".$term") })
        })
    if ($missing.Count -gt 0) {
        throw "${What}: these Name= terms matched no test: $($missing -join ', ')"
    }

    # Each ~ term (FullyQualifiedName~, ClassName~, Name~) is listed on its
    # own: a typo in one must not stay green beside a term that matches. Side by
    # side, as each listing starts a test host.
    $contains = @([regex]::Matches($Filter, '(?:^|[|(])\s*(\w+~[^|&()]+)') | ForEach-Object { $_.Groups[1].Value.Trim() })
    $empty = @($contains | ForEach-Object -ThrottleLimit 6 -Parallel {
            $listed = dotnet test $using:Target -c Release --no-build --list-tests --filter $_ 2>&1
            if (-not ($listed | Where-Object { "$_" -match '^\s{4}\S' })) { $_ }
        })
    if ($empty.Count -gt 0) {
        throw "${What}: these ~ terms matched no test: $($empty -join ', ')"
    }
}

# dotnet test on one target and filter. In CI the tests the filter selects are
# listed first (--list-tests honours --filter; a few seconds of discovery), so
# each line can be numbered against the total; elsewhere it runs as it always did.
# $LASTEXITCODE is the test run's.
function Invoke-DotnetTest {
    param([string]$Target, [string]$Filter, [string[]]$Rest)
    if ($env:SSH_TEST_VERBOSE -ne '1') {
        dotnet test $Target -c Release --filter $Filter @Rest
        return
    }

    $noBuild = @($Rest | Where-Object { $_ -eq '--no-build' })
    $listed = dotnet test $Target -c Release @noBuild --list-tests --filter $Filter 2>&1
    $total = @($listed | Where-Object { $_ -match '^\s{4}\S' }).Count
    dotnet test $Target -c Release --filter $Filter @Rest | Format-TestLine -Total $total
}

# The fixture container is one LXC for every machine and every test process: a
# run that tests against it takes /srv/shh/run.lock first and holds it until its
# last test ends, so two runs never restart it under each other or kill each
# other's sessions (vetting K-2, L-16). Every path here that runs tests with
# SSH_FIXTURE_REMOTE set takes it: the acceptance fixture phase, -Acceptance
# -NoTest and the unit/live tests. ci\fixture-lock.ps1 holds the lock itself
# (the heartbeat, the stale takeover) and is how a test run by hand takes it.
# The WSL-local fixture needs no lock.
. (Join-Path $PSScriptRoot 'ci\fixture-lock.ps1')
$script:fixtureLockRemote = $null
$script:fixtureLockSshArgs = @()
function Enter-RunFixtureLock {
    $remote = $env:SSH_FIXTURE_REMOTE
    if (-not $remote -or $script:fixtureLockRemote) {
        return
    }

    $sshArgs = Get-FixtureSshArgs $PSScriptRoot
    Enter-FixtureLock $remote $sshArgs $headCommit
    $script:fixtureLockRemote = $remote
    $script:fixtureLockSshArgs = $sshArgs
}

function Exit-RunFixtureLock {
    if (-not $script:fixtureLockRemote) {
        return
    }

    $remote = $script:fixtureLockRemote
    $script:fixtureLockRemote = $null
    try {
        $null = Exit-FixtureLock $remote $script:fixtureLockSshArgs
    }
    catch {
        Write-Warning "the fixture lock could not be released: $($_.Exception.Message)"
    }
}

# The commit whose build and publish are in this folder, written after a
# publish and removed before the next build starts, so a failed or
# interrupted build is never reused.
$builtMarker = Join-Path $PSScriptRoot 'artifacts\built.txt'
$headCommit = (git -C $PSScriptRoot rev-parse HEAD 2>$null)
# A focused run skips compressing the exe, the slowest part of a publish. Only
# another focused run may reuse such a build: a gate tests the exe as it ships.
$compress = -not $Only
$plainMarker = Join-Path $PSScriptRoot 'artifacts\publish\uncompressed.txt'
$reuse = $false
if ($ReuseBuild -and -not $Version -and $headCommit -and (Test-Path $builtMarker)) {
    $reuse = ((Get-Content $builtMarker -Raw).Trim() -eq $headCommit) -and
        (-not $compress -or -not (Test-Path $plainMarker)) -and
        (Test-Path (Join-Path $PSScriptRoot 'GlitchPipe.exe')) -and
        (Test-Path (Join-Path $PSScriptRoot 'tests\Ssh.Tests\bin\Release\net11.0-windows\Ssh.Tests.dll')) -and
        -not (git -C $PSScriptRoot status --porcelain --untracked-files=no)
}
if (-not $reuse) { Remove-Item $builtMarker -ErrorAction SilentlyContinue }

# Builds put aside to look at (artifacts\look*, artifacts\publish-*) go after a week.
# An open one cannot be deleted and stays, and so does one with settings beside its
# exe (PLAN.md 4.7); artifacts\publish is not one of them.
Get-ChildItem (Join-Path $PSScriptRoot 'artifacts') -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '^(look|look-.+|publish-.+)$' } |
    Where-Object { -not (Get-ChildItem $_.FullName -File -Recurse | Where-Object LastWriteTime -gt (Get-Date).AddDays(-7)) } |
    Where-Object { (Test-Path "$($_.FullName)\GlitchPipe\sessions.json*", "$($_.FullName)\GlitchPipe\settings.json*") -notcontains $true } |
    ForEach-Object {
        Write-Host "removing the old build $($_.FullName)"
        Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }

try {
# What has moved since the pins were chosen: a newer SDK, a newer WindowsDesktop
# (WPF) runtime pack, outdated packages, a newer Forgejo runner, or a change in
# dotnet/wpf#11842. Information only: a report never fails the build. It runs
# beside the tests, wherever they come, and never beside a build or a publish:
# both restore into obj/, as it does.
function Start-UpdateCheck {
    if ($NoUpdateCheck -or $script:updateJob) { return }
    $script:updateJob = Start-Job -ScriptBlock {
        param($script)
        & $script -Quiet
    } -ArgumentList (Join-Path $PSScriptRoot 'check-updates.ps1')
}

Invoke-Phase 'ssh.net' {
    if ($reuse) { Write-Host "reusing the build of $headCommit"; return }
    # The committed terminal control must come from the patch and the Microsoft
    # commit that stand here (external/terminal/build.ps1 writes both down).
    $terminal = Join-Path $PSScriptRoot 'external\terminal'
    $from = Get-Content (Join-Path $terminal 'bin\BUILT-FROM') -Raw
    $commit = [regex]::Match((Get-Content (Join-Path $terminal 'build.ps1') -Raw), "\`$Commit = '([0-9a-f]{40})'").Groups[1].Value
    $patch = (Get-FileHash (Join-Path $terminal 'fkshh.patch') -Algorithm SHA256).Hash.ToLowerInvariant()
    if (-not $commit -or -not $from.Contains("$commit  microsoft") -or -not $from.Contains("$patch  fkshh.patch")) {
        throw 'external/terminal/bin was not built from this fkshh.patch and commit: run external\terminal\build.ps1 and commit bin with it'
    }

    # SSH.NET with the Kerberos patch, built once into external/sshnet/packages.
    & (Join-Path $PSScriptRoot 'external\sshnet\build.ps1')
}

if (-not $NoTest) {
    Invoke-Phase 'build' {
        if ($reuse) { Write-Host 'reused'; return }
        dotnet build ssh.slnx -c Release @versionArgs
        if ($LASTEXITCODE -ne 0) { throw "dotnet build failed ($LASTEXITCODE)" }
    }

    # Without -Acceptance the unit/live tests run here, before publishing, so a
    # failing test stops the build before an exe is made (with -Acceptance they
    # run beside the UI tests below instead).
    if (-not $Acceptance) {
        Start-UpdateCheck
        Invoke-Phase 'unit/live' {
            Remove-Item Env:SSH_ACCEPTANCE -ErrorAction SilentlyContinue
            # Against the container the live tests kill sessions there
            # (ssh_kill.sh): the run lock first.
            try {
                Enter-RunFixtureLock
                $testArgs = @(Get-TestArgs 'unit-live')
                Invoke-DotnetTest 'ssh.slnx' 'TestCategory!=Acceptance&TestCategory!=WindowsRdp' (@('--no-build') + $testArgs)
                if ($LASTEXITCODE -ne 0) { throw "unit/live tests failed ($LASTEXITCODE)" }
            }
            finally {
                Exit-RunFixtureLock
            }
        }
        if ($script:updateJob) { $null = Wait-Job $script:updateJob }
    }
}

Invoke-Phase 'publish' {
    if ($reuse) {
        $script:target = Join-Path $PSScriptRoot 'GlitchPipe.exe'
        Write-Host "reused $script:target"
        return
    }

    $publish = Join-Path $PSScriptRoot 'artifacts\publish'
    $record = Join-Path $publish 'build.txt'
    Remove-Item $record -ErrorAction SilentlyContinue
    # A release has its commit's time, so that it is the same exe wherever it is built.
    $built = [DateTimeOffset]::UtcNow
    if ($Version) {
        $seconds = git show -s --no-show-signature --format=%ct HEAD
        if ($seconds -notmatch '^\d+$') { throw "the commit's time could not be read: '$seconds'" }
        $built = [DateTimeOffset]::FromUnixTimeSeconds([long]$seconds)
    }
    $buildTime = $built.ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture)
    # It decides which .NET the exe carries (global.json: the newest 11, never a preview).
    Write-Host "SDK $(dotnet --version)"
    dotnet publish src\Ssh.App\Ssh.App.csproj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true `
        "-p:EnableCompressionInSingleFile=$($compress.ToString().ToLowerInvariant())" `
        "-p:BuildTime=$buildTime" `
        -o $publish @versionArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

    if ($compress) { Remove-Item $plainMarker -ErrorAction SilentlyContinue }
    else { Set-Content -Path $plainMarker -Value 'a focused run' -Encoding ascii }

    # Ssh.App.exe: the exe's name before, left in the folder by an older build.
    $exes = @(Get-ChildItem $publish -Filter *.exe | Where-Object Name -ne 'Ssh.App.exe')
    if ($exes.Count -ne 1) { throw "expected exactly one exe in $publish, found $($exes.Count)" }

    # What a release was built from, for its page. A release goes on without it.
    if ($Version) {
        Write-Host "sha256 of the exe: $((Get-FileHash -LiteralPath $exes[0].FullName -Algorithm SHA256).Hash.ToLowerInvariant())"
        try { & (Join-Path $PSScriptRoot 'ci\build-record.ps1') -Version $Version -Exe $exes[0].FullName -BuildTime $buildTime -Out $record }
        catch { Write-Warning "no build record: $($_.Exception.Message)" }
    }

    $script:target = Join-Path $PSScriptRoot 'GlitchPipe.exe'
    $rootBusy = $false
    try { Copy-Item $exes[0].FullName $script:target -Force }
    catch [IO.IOException] {
        # Only a file in use (ERROR_SHARING_VIOLATION): somebody runs that app.
        if ($_.Exception.HResult -ne -2147024864) { throw }
        $rootBusy = $true
        Write-Host "$script:target is running and stays as it is; the new build is $($exes[0].FullName)"
        $script:target = $exes[0].FullName
    }
    # A Low-integrity label (sandboxed checkout) stops the single-file bundle from
    # extracting to %TEMP%; see TOOLING.md.
    icacls $script:target /setintegritylevel Medium | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls could not set Medium integrity on $script:target ($LASTEXITCODE)" }

    $size = (Get-Item $script:target).Length
    Write-Host ("built {0} ({1:N0} bytes, {2:N1} MiB)" -f $script:target, $size, ($size / 1MB))

    # What -ReuseBuild looks for. Only for a whole build (the tests too) of a
    # committed tree with no version stamp.
    if (-not $NoTest -and -not $Version -and $headCommit -and -not $rootBusy -and
        -not (git -C $PSScriptRoot status --porcelain --untracked-files=no)) {
        Set-Content -Path $builtMarker -Value $headCommit -Encoding ascii
    }
}

Start-UpdateCheck

# What is in front before the UI tests start: another program's window there
# keeps the app's windows from the front and fails every focus test (nightly
# 786: a Windows Terminal left open on the laptop). The process only, never
# the window's title.
function Write-Foreground {
    try {
        if (-not ('GlitchPipeBuild.Foreground' -as [type])) {
            Add-Type -Namespace GlitchPipeBuild -Name Foreground -MemberDefinition @'
[DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr hwnd, out uint pid);
[DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern System.IntPtr GetWindowLongPtr(System.IntPtr hwnd, int index);
[DllImport("user32.dll")] public static extern bool ShowWindowAsync(System.IntPtr hwnd, int command);
'@
        }

        $hwnd = [GlitchPipeBuild.Foreground]::GetForegroundWindow()
        if ($hwnd -eq [IntPtr]::Zero) {
            Write-Host 'foreground before the UI tests: none (a locked or switched desktop?)'
            return
        }

        [uint32]$owner = 0
        $null = [GlitchPipeBuild.Foreground]::GetWindowThreadProcessId($hwnd, [ref]$owner)
        $name = (Get-Process -Id $owner -ErrorAction SilentlyContinue).ProcessName
        # GWL_EXSTYLE has WS_EX_TOPMOST (0x8) for a window pinned on top.
        $topmost = ([GlitchPipeBuild.Foreground]::GetWindowLongPtr($hwnd, -20).ToInt64() -band 0x8) -ne 0
        Write-Host ("foreground before the UI tests: {0} (pid {1}){2}" -f $name, $owner, $(if ($topmost) { ', pinned on top' } else { '' }))
        # The desktop and taskbar (explorer) are left alone; SW_MINIMIZE (6)
        # keeps the window and what is in it.
        if ($ClearForeground -and $name -and $name -ne 'explorer') {
            $null = [GlitchPipeBuild.Foreground]::ShowWindowAsync($hwnd, 6)
            Write-Host "foreground before the UI tests: minimized $name so the app's windows can come to the front"
        }
    }
    catch {
        Write-Host "foreground before the UI tests: unknown ($($_.Exception.Message))"
    }
}

if ($Acceptance) {
    Write-Foreground
    $env:SSH_ACCEPTANCE = '1'
    $env:SSH_ACCEPTANCE_EXE = $script:target
    try {
        # A release runs the tests in the release set (TestCategory=Release); the
        # nightly and a gate by hand run every acceptance test (-Full).
        $filter = if ($Full) { 'TestCategory=Acceptance' } else { 'TestCategory=Acceptance&TestCategory=Release' }
        # These stop and restart the fixture; they run after the overlap, when
        # no live test is connecting. None is in the release set.
        $restartTests = 'Five_tabs_and_a_server_going_away', 'A_lost_connection_retries_then_waits_for_r',
            'The_form_connects_refuses_and_asks', 'Reconnect_asks_for_the_proxy_password'
        $restartFilter = 'Name=' + ($restartTests -join '|Name=')

        if ($NoTest) {
            # Nothing to overlap: one process runs the acceptance tests as before.
            Invoke-Phase 'acceptance' {
                # The tests start the container's fixture themselves (up.sh)
                # and the restart tests stop it (down.sh): the run lock
                # first, released in the finally below.
                Enter-RunFixtureLock
                $trx = @(Get-TestArgs 'acceptance')
                Invoke-DotnetTest 'tests\Ssh.Tests\Ssh.Tests.csproj' $filter $trx
                if ($LASTEXITCODE -ne 0) { throw "acceptance tests failed ($LASTEXITCODE)" }
            }
        }
        else {
            # The unit/live tests do not stop the fixture and need no window, so
            # they run while the UI tests do; only these two are held back. The
            # fixture must be up before both processes start: the live tests do
            # not start it themselves, and starting it here also proves it is up.
            Invoke-Phase 'fixture' {
                $remote = $env:SSH_FIXTURE_REMOTE
                if ($remote) {
                    $key = Join-Path $PSScriptRoot '.fixture-host\id_ed25519'
                    $known = Join-Path $PSScriptRoot '.fixture-host\known_hosts'
                    $sshArgs = Get-FixtureSshArgs $PSScriptRoot

                    # One run at a time on the shared fixture (vetting K-2/L-16):
                    # the lock is taken before the sync and held until this
                    # run's last test ends.
                    Enter-RunFixtureLock

                    # Container mode: sync the scripts and unit, start the
                    # fixture over ssh, then bring its out/ back for the tests.
                    & (Join-Path $PSScriptRoot 'tests\sshd\sync.ps1')
                    if ($LASTEXITCODE -ne 0) { throw "the fixture sync failed ($LASTEXITCODE)" }
                    # Stop the old daemons first: a .conf-only sync must not be
                    # tested against a process started from the previous copy.
                    $fixture = & ssh.exe @sshArgs $remote 'bash /srv/shh/tests/sshd/down.sh >/dev/null 2>&1 || true; bash /srv/shh/tests/sshd/up.sh' 2>&1
                    if (($fixture -join "`n") -notmatch 'fixture is up') {
                        throw "the fixture container did not start: $($fixture -join ' ')"
                    }

                    $localOut = Join-Path $PSScriptRoot 'tests\sshd\out'
                    Remove-Item $localOut -Recurse -Force -ErrorAction SilentlyContinue
                    & scp.exe -r -i $key -o 'IdentitiesOnly=yes' -o "UserKnownHostsFile=$known" -o 'BatchMode=yes' "${remote}:/srv/shh/tests/sshd/out" (Join-Path $PSScriptRoot 'tests\sshd')
                    if ($LASTEXITCODE -ne 0) {
                        throw "copying the fixture out/ failed ($LASTEXITCODE)"
                    }

                    if (-not $env:SSH_TEST_HOST) {
                        $env:SSH_TEST_HOST = ($remote -split '@')[-1]
                        $script:setTestHost = $true
                    }

                    Write-Host "fixture: container at $($env:SSH_TEST_HOST); out/ copied locally"
                }
                else {
                    # Always, about 2 s: open ports may be another checkout's
                    # fixture, with other keys, or one with an older configuration.
                    $fixture = & wsl.exe -e bash tests/sshd/up.sh 2>&1
                    if (($fixture -join "`n") -notmatch 'fixture is up') {
                        throw "the fixture did not start: $($fixture -join ' ')"
                    }
                }

                # The acceptance class would otherwise run up.sh once more.
                $env:SSH_FIXTURE_UP = '1'
            }

            $overlapFilter = if ($Full) {
                "$filter&Name!=" + ($restartTests -join '&Name!=')
            } else {
                $filter
            }

            if ($Only) {
                Invoke-Phase 'only' {
                    # A filter that selects nothing, or names a test that is not
                    # there, is not a green run (vetting K-4).
                    Assert-FilterSelects 'tests\Ssh.Tests\Ssh.Tests.csproj' $Only 'the focused run'
                    $trx = @(Get-TestArgs 'only')
                    Invoke-DotnetTest 'tests\Ssh.Tests\Ssh.Tests.csproj' $Only (@('--no-build') + $trx)
                    if ($LASTEXITCODE -ne 0) { throw "the focused tests failed ($LASTEXITCODE)" }
                }
            }
            else {
            Invoke-Phase 'terminal native' {
                $nativeTrx = @(Get-TestArgs 'terminal-native')
                Invoke-DotnetTest 'ssh.slnx' 'FullyQualifiedName~TerminalNativeTests' (@('--no-build') + $nativeTrx)
                if ($LASTEXITCODE -ne 0) { throw "the terminal native tests failed ($LASTEXITCODE)" }
            }

            Invoke-Phase 'tests (overlap)' {
                $consoleDir = Join-Path $PSScriptRoot 'artifacts\faster-suite'
                New-Item -ItemType Directory -Force $consoleDir | Out-Null
                $unitOut = Join-Path $consoleDir 'unit-live.console.log'
                $unitErr = Join-Path $consoleDir 'unit-live.console.err'
                $unitTrx = @(Get-TestArgs 'unit-live')
                $unitArgs = @('test', 'ssh.slnx', '-c', 'Release', '--no-build', '--filter', 'TestCategory!=Acceptance&TestCategory!=WindowsRdp&FullyQualifiedName!~TerminalNativeTests') + $unitTrx
                $unit = Start-Process dotnet -ArgumentList $unitArgs -WorkingDirectory $PSScriptRoot `
                    -NoNewWindow -PassThru -RedirectStandardOutput $unitOut -RedirectStandardError $unitErr

                $trx = @(Get-TestArgs 'acceptance')
                Invoke-DotnetTest 'tests\Ssh.Tests\Ssh.Tests.csproj' $overlapFilter (@('--no-build') + $trx)
                $acceptanceCode = $LASTEXITCODE

                $unit.WaitForExit()
                # The unit/live run's own output: in CI (SSH_TEST_VERBOSE) all of
                # it, one line per test, so the log has every test's time; it
                # comes as one block here because the run overlapped the above.
                if ($env:SSH_TEST_VERBOSE -eq '1') {
                    Write-Host ''
                    Write-Host '-- unit/live tests (ran beside the acceptance tests) --'
                    $unitLines = @(Get-Content $unitOut -ErrorAction SilentlyContinue)
                    $unitTotal = @($unitLines | Where-Object { $_ -match '^\s+(Passed|Failed|Skipped)\s' }).Count
                    $unitLines | Format-TestLine -Total $unitTotal
                }
                else {
                    Get-Content $unitOut -Tail 3 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host $_ }
                }
                Get-Content $unitErr -Tail 6 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host $_ }
                if ($unit.ExitCode -ne 0) { throw "unit/live tests failed ($($unit.ExitCode))" }
                if ($acceptanceCode -ne 0) { throw "acceptance tests failed ($acceptanceCode)" }
            }

            if ($Full) {
                Invoke-Phase 'fixture tests' {
                    $trx = @(Get-TestArgs 'fixture-tests')
                    Invoke-DotnetTest 'tests\Ssh.Tests\Ssh.Tests.csproj' $restartFilter (@('--no-build') + $trx)
                    if ($LASTEXITCODE -ne 0) { throw "the fixture tests failed ($LASTEXITCODE)" }
                }

                # The real Windows host tests drive the exe and open windows, so
                # they run alone, after every other UI test. Only when asked
                # for with -WindowsRdp and the host is named: the nightly asks,
                # other gates don't (the user, 2026-12-01: slow, and the
                # fixture's xrdp tests already cover RDP).
                if ($WindowsRdp -and $env:SSH_WINRDP_HOST) {
                    Invoke-Phase 'windows rdp' {
                        $trx = @(Get-TestArgs 'windows-rdp')
                        Invoke-DotnetTest 'tests\Ssh.Tests\Ssh.Tests.csproj' 'TestCategory=WindowsRdp' (@('--no-build') + $trx)
                        if ($LASTEXITCODE -ne 0) { throw "the Windows host tests failed ($LASTEXITCODE)" }
                    }
                }
            }
            }
        }
    }
    finally {
        # SSH_FIXTURE_UP is this run's word only; left set, it would tell a
        # later test run in the same shell that the fixture is up.
        Remove-Item Env:SSH_ACCEPTANCE, Env:SSH_ACCEPTANCE_EXE, Env:SSH_FIXTURE_UP -ErrorAction SilentlyContinue
        if ($script:setTestHost) {
            Remove-Item Env:SSH_TEST_HOST -ErrorAction SilentlyContinue
        }

        # The container's run lock belongs to this run only until its tests end.
        Exit-RunFixtureLock
    }
}

if ($script:updateJob) {
    Invoke-Phase 'update check' {
        try {
            Receive-Job -Job $script:updateJob -Wait -AutoRemoveJob | ForEach-Object { Write-Host $_ }
        }
        catch {
            Write-Warning "update check failed: $($_.Exception.Message)"
        }
        finally {
            $script:updateJob = $null
        }
    }
}

if ($Release) {
    Invoke-Phase 'release' {
        & (Join-Path $PSScriptRoot 'ci\publish-release.ps1') -Tag $Version -Exe $script:target
    }
}

}
finally {
    # No path leaves the container's lock held (each also releases its own).
    Exit-RunFixtureLock

    # A failed phase still reports where the time went, and leaves no job behind.
    if ($script:updateJob) {
        try {
            Receive-Job -Job $script:updateJob -Wait | ForEach-Object { Write-Host $_ }
        }
        catch {
            Write-Warning "update check failed: $($_.Exception.Message)"
        }

        Remove-Job -Job $script:updateJob -Force -ErrorAction SilentlyContinue
        $script:updateJob = $null
    }

    $total.Stop()
    $sum = ($timings | Measure-Object -Property Seconds -Sum).Sum
    Write-Host ''
    Write-Host 'phase timings:'
    foreach ($entry in $timings) {
        Write-Host ("  {0,-14} {1,7:N1} s" -f $entry.Phase, $entry.Seconds)
    }
    Write-Host ("  {0,-14} {1,7:N1} s" -f 'overhead', ($total.Elapsed.TotalSeconds - $sum))
    Write-Host ("  {0,-14} {1,7:N1} s" -f 'total', $total.Elapsed.TotalSeconds)
}
