# infra.ps1 - the setup's addresses, logins and private paths (TOOLING.md "Infra").
# Dot-source this file; the values come from infra.env, never from this repository.

function Get-InfraFile {
    param([string]$Path)
    if (-not $Path) {
        $Path = if ($env:GLITCHPIPE_INFRA) { $env:GLITCHPIPE_INFRA } else { 'C:\utils\signing-keys\infra.env' }
    }
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "no infra.env at ${Path}: see TOOLING.md, Infra"
    }

    return $Path
}

# The file's NAME=value lines as a hashtable; values are taken as they stand.
function Get-Infra {
    param([string]$Path)
    $file = Get-InfraFile -Path $Path
    $values = @{}
    foreach ($line in [System.IO.File]::ReadAllText($file).Split("`n")) {
        if ($line.EndsWith("`r", [System.StringComparison]::Ordinal)) {
            $line = $line.Substring(0, $line.Length - 1)
        }

        if ($line.Trim().Length -eq 0 -or $line.TrimStart().StartsWith('#')) {
            continue
        }

        $at = $line.IndexOf('=')
        if ($at -le 0) {
            continue
        }

        $name = $line.Substring(0, $at).Trim()
        if ($name.Length -gt 0) {
            $values[$name] = $line.Substring($at + 1)
        }
    }

    return $values
}

# Text without this setup's private names: the fixture's and the Windows host's
# address, this computer's name and the user's folder. A CI run's log and zip can
# be read by anyone.
function Hide-Private {
    param([Parameter(ValueFromPipeline)][AllowEmptyString()][AllowNull()][string]$Text)
    begin {
        $values = Get-Infra
        $names = @(
            @("$($values['FIXTURE_USER'])@$($values['FIXTURE_HOST'])", '<fixture>'),
            @($values['FIXTURE_HOST'], '<fixture>'),
            @($values['RDP_VM_HOST'], '<windows host>'),
            @($env:USERPROFILE, '~'),
            @("$env:COMPUTERNAME\$env:USERNAME", '<build machine>'),
            @($env:COMPUTERNAME, '<build machine>')
        ) | Where-Object { $_[0] -and $_[0] -ne '@' }
    }
    process {
        foreach ($name in $names) { $Text = $Text.Replace($name[0], $name[1], [StringComparison]::OrdinalIgnoreCase) }
        $Text
    }
}

# The same for the text files under these paths. In XML the new names stand escaped.
function Hide-PrivateFile {
    param([string[]]$Path)
    foreach ($file in Get-ChildItem $Path -Recurse -File -ErrorAction SilentlyContinue | Where-Object Extension -in '.txt', '.log', '.err', '.trx') {
        try {
            $old = [IO.File]::ReadAllText($file.FullName)
            $new = $old | Hide-Private
            if ($file.Extension -eq '.trx') { $new = $new -replace '<(fixture|windows host|build machine)>', '&lt;$1&gt;' }
            if ($new -cne $old) { [IO.File]::WriteAllText($file.FullName, $new) }
        }
        catch { Write-Host "not looked through for private names: $($file.Name)" }
    }
}

# Stops a run while a round is on at the build laptop: its agent keeps this file then, and makes it new before every
# task. One that is three hours old is left from a round that ended without a word: that is said, and the run goes on.
function Assert-NoRound {
    param([string]$Path = (Join-Path $env:USERPROFILE 'round.lock'))
    $file = Get-Item -LiteralPath $Path -ErrorAction Ignore
    if (-not $file) { return }
    $branch, $since = "$(Get-Content -LiteralPath $Path -TotalCount 1 -ErrorAction Ignore)" -split ' '
    $branch = $branch -replace '[^A-Za-z0-9._/-]'
    $branch = $branch.Substring(0, [Math]::Min(100, $branch.Length))
    if (((Get-Date) - $file.LastWriteTime).TotalHours -ge 3) {
        return "round.lock ($branch) is older than three hours: ignored"
    }

    $at = [datetime]::MinValue
    $since = if ([datetime]::TryParse("$since", [ref]$at)) { ", since $($at.ToString('yyyy-MM-dd HH:mm'))" } else { '' }
    throw "a round is running here: $branch$since"
}

# One value from the file; a missing key stops the script.
function Get-InfraValue {
    param([Parameter(Mandatory)][string]$Name, [string]$Path)
    $values = Get-Infra -Path $Path
    if (-not $values.ContainsKey($Name)) {
        throw "infra.env has no $Name"
    }

    return $values[$Name]
}
