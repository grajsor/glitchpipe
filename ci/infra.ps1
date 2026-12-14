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

# One value from the file; a missing key stops the script.
function Get-InfraValue {
    param([Parameter(Mandatory)][string]$Name, [string]$Path)
    $values = Get-Infra -Path $Path
    if (-not $values.ContainsKey($Name)) {
        throw "infra.env has no $Name"
    }

    return $values[$Name]
}
