#!/usr/bin/env pwsh
# vm-probe.ps1 - focused tests on the build VM, the lean check between full
# gates. It is the VM's %USERPROFILE%\probe.ps1, run by the Interactive
# scheduled task shh-probe in the unlocked console session (UI tests need it).
#
# It reads %USERPROFILE%\probe-request.json:
#   { "runs": [ { "ref": "<branch>", "filter": "<dotnet test --filter>" }, ... ] }
# and for each run checks out origin/<ref>, builds SSH.NET and the solution,
# publishes the exe, copies the fixture's out/ from the container (the fixture
# must already be up there), and runs the filter. artifacts\probe.log gets the
# build and result lines, the failures' messages, and "probe done" last; each
# run's whole test output is artifacts\probe-<n>.txt.
#
# Start it from the development machine (TOOLING.md "CI"): write the request,
# then Start-ScheduledTask shh-probe. A CI run that arrives meanwhile waits
# for it (at most 20 minutes). This copy in the repo is the source: after
# changing it, copy it to %USERPROFILE%\probe.ps1 on the VM, and ci\infra.ps1 beside it.
Set-Location (Join-Path $env:USERPROFILE 'repos\shh')
. (Join-Path $PSScriptRoot 'infra.ps1')
$fixtureUser = Get-InfraValue 'FIXTURE_USER'
$fixtureHost = Get-InfraValue 'FIXTURE_HOST'
$requestPath = (Join-Path $env:USERPROFILE 'probe-request.json')
$log = 'artifacts\probe.log'
New-Item -ItemType Directory -Force artifacts | Out-Null
"probe started $(Get-Date -Format 'HH:mm:ss')" | Out-File $log -Encoding utf8
function Write-Log([string]$text) { $text | Out-File $log -Append -Encoding utf8 }

try {
    Assert-NoRound | ForEach-Object { Write-Log $_ }
    $request = Get-Content $requestPath -Raw | ConvertFrom-Json
    $env:SSH_ACCEPTANCE = '1'
    # Not the root's copy: that one stays an older build while somebody runs it.
    $env:SSH_ACCEPTANCE_EXE = "$PWD\artifacts\publish\GlitchPipe.exe"
    $env:SSH_FIXTURE_REMOTE = "$fixtureUser@$fixtureHost"
    $env:SSH_TEST_HOST = $fixtureHost
    $env:SSH_FIXTURE_UP = '1'
    git fetch -q --prune --force origin 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'git fetch failed' }
    $n = 0
    foreach ($run in $request.runs) {
        $n++
        Write-Log "--- run ${n}: $($run.ref): $($run.filter)"
        git checkout -q --force --detach "origin/$($run.ref)" 2>&1 | ForEach-Object { Write-Log "$_" }
        if ($LASTEXITCODE -ne 0) { Write-Log "no such ref '$($run.ref)'"; continue }
        Write-Log "commit $(git log --oneline -1)"

        # SSH.NET with the fkshh patch comes from external/sshnet/packages,
        # which is not in git: a new patch version must be built first.
        & .\external\sshnet\build.ps1 *>&1 | Select-Object -Last 1 | ForEach-Object { Write-Log "sshnet: $_" }
        dotnet build ssh.slnx -c Release 2>&1 | Select-String 'Warning\(s\)|Error\(s\)' | ForEach-Object { Write-Log $_.Line.Trim() }
        # Or the tests would run on the build that the run before left here.
        if ($LASTEXITCODE -ne 0) { Write-Log "run ${n}: the build failed"; continue }
        & .\build.ps1 -NoTest -NoUpdateCheck *>&1 | Select-String '^built ' | ForEach-Object { Write-Log $_.Line }

        Remove-Item tests\sshd\out -Recurse -Force -ErrorAction SilentlyContinue
        & scp.exe -q -r -i .fixture-host\id_ed25519 -o IdentitiesOnly=yes -o UserKnownHostsFile=.fixture-host\known_hosts `
            -o BatchMode=yes "$fixtureUser@${fixtureHost}:/srv/shh/tests/sshd/out" tests\sshd
        if (-not (Test-Path tests\sshd\out\modern.log)) { Write-Log 'the fixture out/ could not be copied; is it up?' }

        $out = "artifacts\probe-$n.txt"
        # The container is one fixture for every machine: its run lock first,
        # where this ref has ci\fixture-lock.ps1 (vetting V12-4).
        $lock = Join-Path $PWD 'ci\fixture-lock.ps1'
        $locked = $false
        if (Test-Path $lock) {
            try {
                & $lock take *>&1 | ForEach-Object { Write-Log "$_" }
                $locked = $true
            }
            catch {
                Write-Log "run ${n} skipped: $($_.Exception.Message)"
                continue
            }
        }
        try {
            dotnet test tests\Ssh.Tests\Ssh.Tests.csproj -c Release --no-build --filter $run.filter *> $out
        }
        finally {
            if ($locked) { & $lock release *>&1 | ForEach-Object { Write-Log "$_" } }
        }
        Get-Content $out | Select-String -Context 0, 8 '^\s*Failed |No test matches' | ForEach-Object { Write-Log $_.ToString().TrimEnd() }
        Get-Content $out | Select-String '^(Passed|Failed|Skipped)!' | ForEach-Object { Write-Log $_.Line.Trim() }
    }
}
catch { Write-Log "probe error: $($_.Exception.Message)" }
finally {
    Remove-Item $requestPath -ErrorAction SilentlyContinue
    Write-Log "probe done $(Get-Date -Format 'HH:mm:ss')"
}
