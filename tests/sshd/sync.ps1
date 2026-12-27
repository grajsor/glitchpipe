#!/usr/bin/env pwsh
# tests/sshd/sync.ps1 - copy tests/sshd to the fixture container and install
# its systemd unit. The caller sets SSH_FIXTURE_REMOTE=user@host (or passes
# -Remote); without it there is nothing to sync.
#
# Only /srv/shh and /etc/systemd/system/shh-fixture.service are touched. The
# fixture's out/ directory stays on the container and is never replaced.
[CmdletBinding()]
param(
    [string]$Remote = $env:SSH_FIXTURE_REMOTE,
    [string]$KeyPath,
    [string]$KnownHosts
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Destination = '/srv/shh/tests/sshd' # the unit and the tests name it, too

if ([string]::IsNullOrWhiteSpace($Remote)) {
    throw 'sync.ps1: set SSH_FIXTURE_REMOTE=user@host or pass -Remote'
}

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if ([string]::IsNullOrWhiteSpace($KeyPath)) {
    $KeyPath = Join-Path $repo '.fixture-host\id_ed25519'
}
if ([string]::IsNullOrWhiteSpace($KnownHosts)) {
    $KnownHosts = Join-Path $repo '.fixture-host\known_hosts'
}
if (-not (Test-Path -LiteralPath $KeyPath)) {
    throw "sync.ps1: no key at $KeyPath"
}

$ssh = (Get-Command ssh.exe -ErrorAction Stop).Source
$tar = (Get-Command tar.exe -ErrorAction Stop).Source
$sshOptions = @(
    '-i', $KeyPath,
    '-o', 'IdentitiesOnly=yes',
    '-o', "UserKnownHostsFile=$KnownHosts",
    '-o', 'StrictHostKeyChecking=accept-new',
    '-o', 'BatchMode=yes',
    '-o', 'ConnectTimeout=15',
    '-o', 'ServerAliveInterval=15',
    '-o', 'ServerAliveCountMax=4'
)

function Invoke-Ssh {
    param([Parameter(Mandatory)][string]$Command)

    # -n: no input. Windows' ssh.exe waited on the scheduled task's input
    # after the command had finished and hung a run (focus 696).
    & $ssh -n @sshOptions $Remote $Command
    if ($LASTEXITCODE -ne 0) {
        throw "sync.ps1: ssh $Remote failed ($LASTEXITCODE): $Command"
    }
}

$install = @"
set -e
if ! cmp -s '$Destination/shh-fixture.service' /etc/systemd/system/shh-fixture.service; then
    sudo install -m 644 '$Destination/shh-fixture.service' /etc/systemd/system/shh-fixture.service
    sudo systemctl daemon-reload
    echo 'sync: unit installed'
fi
sudo systemctl enable shh-fixture.service
# Make the tree readable for sshtest, but never descend into out/: its
# private keys must keep the 600 that up.sh's umask gives them. The
# directories sshd needs to traverse are restored at 711 below.
sudo find /srv/shh -path '*/out' -prune -o -exec chmod a+rX,go-w {} +
# out/ holds keys and the password; the directory is 711 so sshd's
# sshtest-side KRB5_CONFIG read can traverse it, while the files stay private.
if [ -d '$Destination/out' ]; then
    sudo chmod 711 '$Destination/out'
    if [ -d '$Destination/out/krb5' ]; then
        sudo chmod 711 '$Destination/out/krb5'
        if [ -f '$Destination/out/krb5/krb5.conf' ]; then
            sudo chmod 644 '$Destination/out/krb5/krb5.conf'
        fi
    fi
fi
"@

# The files are there already after nearly every earlier run: one login that
# compares their checksums, instead of five that copy them again. Compared, not
# remembered: another ref's sync may have been there since.
$sums = foreach ($file in Get-ChildItem -LiteralPath $PSScriptRoot -Recurse -File -Force) {
    $name = [IO.Path]::GetRelativePath($PSScriptRoot, $file.FullName).Replace('\', '/')
    if (-not $name.StartsWith('out/')) {
        "$((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $name`n"
    }
}
$list = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(-join $sums))
$same = "cd $Destination 2>/dev/null && echo $list | base64 -d | sha256sum -c --status 2>/dev/null && ! grep -rIlq --exclude-dir=out `$'\r' . || exit 0`n$install`necho 'sync: the same files'"
$answer = & $ssh -n @sshOptions $Remote $same
if ($LASTEXITCODE -ne 0) {
    throw "sync.ps1: ssh $Remote failed ($LASTEXITCODE) while comparing the files"
}
if ($answer -contains 'sync: the same files') {
    Write-Host "sync: ${Remote}:$Destination has these files already"
    return
}

Invoke-Ssh "sudo install -d -m 755 $Destination"

$tarFile = Join-Path ([IO.Path]::GetTempPath()) ('shh-fixture-' + [guid]::NewGuid().ToString('N') + '.tar')
try {
    & $tar -cf $tarFile --exclude=out -C $PSScriptRoot .
    if ($LASTEXITCODE -ne 0) {
        throw "sync.ps1: tar failed ($LASTEXITCODE)"
    }

    Write-Host "sync: $PSScriptRoot -> ${Remote}:$Destination"
    $start = [Diagnostics.ProcessStartInfo]::new($ssh)
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($option in $sshOptions) {
        $start.ArgumentList.Add($option)
    }
    $start.ArgumentList.Add($Remote)
    $start.ArgumentList.Add("sudo tar -xf - --no-same-owner -C $Destination")

    $process = [Diagnostics.Process]::Start($start)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $input = [IO.File]::OpenRead($tarFile)
    try {
        $input.CopyTo($process.StandardInput.BaseStream)
    }
    finally {
        $process.StandardInput.Close()
        $input.Dispose()
    }

    $process.WaitForExit()
    $errorText = $stderr.Result
    if (-not [string]::IsNullOrWhiteSpace($stdout.Result)) {
        Write-Verbose $stdout.Result.Trim()
    }
    if ($process.ExitCode -ne 0) {
        throw "sync.ps1: tar over ssh failed ($($process.ExitCode)): $errorText"
    }
    if (-not [string]::IsNullOrWhiteSpace($errorText)) {
        Write-Warning $errorText.Trim()
    }
}
finally {
    Remove-Item -LiteralPath $tarFile -Force -ErrorAction SilentlyContinue
}

# The repository writes LF; a CR that came through the archive would break the
# shebang and the shell scripts, so refuse to install anything over it.
$crCheck = 'grep -rIl --exclude-dir=out $''\r'' ' + $Destination + ' 2>/dev/null || true'
$crFiles = & $ssh -n @sshOptions $Remote $crCheck
if ($LASTEXITCODE -ne 0) {
    throw "sync.ps1: the CR check failed ($LASTEXITCODE)"
}
if ($crFiles) {
    throw "sync.ps1: CR arrived in $($crFiles -join ', ')"
}

Invoke-Ssh $install
Write-Host "sync: $Destination is in place and shh-fixture.service is enabled"
