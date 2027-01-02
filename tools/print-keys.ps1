#!/usr/bin/env pwsh
# print-keys.ps1 - writes the key table of PLANS/5.2-keyboard.md from the rows of
# KeyCommands.List in src/Ssh.App/KeyMap.cs, between the keys markers. A row
# it cannot read stops the script, naming the line, and leaves that file alone.
# Run: pwsh -NoProfile -File tools/print-keys.ps1
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = Split-Path -Parent $PSScriptRoot
$keyMapPath = Join-Path $repo 'src\Ssh.App\KeyMap.cs'
$keyMapName = 'src/Ssh.App/KeyMap.cs'
$planPath = Join-Path $repo 'PLANS\5.2-keyboard.md'
$planName = 'PLANS/5.2-keyboard.md'
$startMarker = '<!-- keys: tools/print-keys.ps1 -->'
$endMarker = '<!-- /keys -->'
$placeNames = [ordered]@{
    Everywhere = 'everywhere'
    Drawer = 'sessions drawer'
    FileTab = 'file tab'
    FindBar = 'find bar'
    PasteBox = 'paste box'
}
$modifiers = @(
    @{ Name = 'Control'; Text = 'Ctrl' }
    @{ Name = 'Alt'; Text = 'Alt' }
    @{ Name = 'Shift'; Text = 'Shift' }
)
$digitKeys = @{
    D0 = '0'; D1 = '1'; D2 = '2'; D3 = '3'; D4 = '4'
    D5 = '5'; D6 = '6'; D7 = '7'; D8 = '8'; D9 = '9'
}

function Stop-WithError([string] $Message) {
    [Console]::Error.WriteLine($Message)
    exit 1
}

function Stop-Row([int] $Line, [string] $Text, [string] $Reason) {
    [Console]::Error.WriteLine(("{0}:{1}: {2}: {3}" -f $keyMapName, $Line, $Reason, $Text.Trim()))
    exit 1
}

function Get-KeyText([string] $Command, [string] $Chord, [int] $Line, [string] $Text) {
    if ($Chord -eq 'KeyChord.None') {
        return 'no key'
    }

    if ($Chord -notmatch '^new\(\s*(?<mods>[^,]+?)\s*,\s*Key\.(?<key>[A-Za-z_][A-Za-z0-9_]*)\s*\)$') {
        Stop-Row $Line $Text "cannot read the key '$Chord'"
    }

    $keyToken = $Matches['key']
    $modsText = $Matches['mods']
    $parts = @($modsText -split '\|' | ForEach-Object { $_.Trim() })
    $present = @{}
    foreach ($token in $parts) {
        if ($token -notmatch '^ModifierKeys\.(?<mod>[A-Za-z]+)$') {
            Stop-Row $Line $Text "cannot read the modifiers '$modsText'"
        }

        $mod = $Matches['mod']
        if ($mod -eq 'None') {
            if ($parts.Count -gt 1) {
                Stop-Row $Line $Text "ModifierKeys.None cannot be combined in '$modsText'"
            }

            continue
        }

        if ($mod -notin @('Control', 'Alt', 'Shift')) {
            Stop-Row $Line $Text "unknown modifier ModifierKeys.$mod"
        }

        if ($present.ContainsKey($mod)) {
            Stop-Row $Line $Text "modifier ModifierKeys.$mod is repeated"
        }

        $present[$mod] = $true
    }

    $modTexts = [System.Collections.Generic.List[string]]::new()
    foreach ($modifier in $modifiers) {
        if ($present.ContainsKey($modifier.Name)) {
            $modTexts.Add($modifier.Text)
        }
    }

    $modText = $modTexts -join '+'
    if ($keyNames -cnotcontains $keyToken) {
        Stop-Row $Line $Text "unknown key Key.$keyToken"
    }

    if ($keyToken -eq 'None') {
        if ($Command -eq 'GoToTab' -and $modText -ne '') {
            return "$modText with a digit"
        }

        if ($Command -in @('FocusGroup', 'MoveTabToGroup') -and $modText -ne '') {
            return "$modText with the arrows"
        }

        Stop-Row $Line $Text "a key with no key name needs goToTab, focusGroup or moveTabToGroup and a modifier"
    }

    $keyText = $keyToken
    if ($keyToken -eq 'OemPlus') {
        $keyText = 'Plus'
    }
    elseif ($keyToken -eq 'OemMinus') {
        $keyText = 'Minus'
    }
    elseif ($digitKeys.ContainsKey($keyToken)) {
        $keyText = $digitKeys[$keyToken]
    }

    if ($modText -ne '') {
        return "$modText+$keyText"
    }

    return $keyText
}

try {
    Add-Type -AssemblyName WindowsBase
}
catch {
    Stop-WithError("cannot load the WPF Key names: $($_.Exception.Message)")
}

$keyNames = @([enum]::GetNames([System.Windows.Input.Key]))
if (-not (Test-Path -LiteralPath $keyMapPath -PathType Leaf)) {
    Stop-WithError("missing $keyMapName")
}

$keyMapLines = [IO.File]::ReadAllLines($keyMapPath)

$commandNames = [System.Collections.Generic.List[string]]::new()
$inCommands = $false
foreach ($line in $keyMapLines) {
    if (-not $inCommands) {
        if ($line -match '^\s*(?:public|internal)?\s*enum\s+KeyCommand\b') {
            $inCommands = $true
        }

        continue
    }

    if ($line -match '^\s*\}') {
        break
    }

    if ($line -match '^\s*([A-Za-z_][A-Za-z0-9_]*)\s*,?\s*(?://.*)?$') {
        $commandNames.Add($Matches[1])
    }
}

if ($commandNames.Count -eq 0) {
    Stop-WithError("$keyMapName`: cannot read enum KeyCommand")
}

$listStart = -1
$listLine = 0
for ($i = 0; $i -lt $keyMapLines.Count; $i++) {
    if ($keyMapLines[$i] -match 'KeyCommandInfo\[\]\s+List\s*=') {
        $listLine = $i + 1
        $rest = $keyMapLines[$i].Substring($keyMapLines[$i].IndexOf('=') + 1).Trim()
        if ($rest -eq '[') {
            $listStart = $i + 1
        }
        else {
            for ($j = $i + 1; $j -lt $keyMapLines.Count; $j++) {
                if ($keyMapLines[$j].Trim() -eq '') {
                    continue
                }

                if ($keyMapLines[$j].Trim() -eq '[') {
                    $listStart = $j + 1
                }

                break
            }
        }

        break
    }
}

if ($listStart -lt 0) {
    Stop-WithError("$keyMapName`: cannot find the rows of KeyCommands.List")
}

$rowPattern = '^\s*new\(\s*KeyCommand\.(?<command>[A-Za-z_][A-Za-z0-9_]*)\s*,\s*KeyPlace\.(?<place>[A-Za-z_][A-Za-z0-9_]*)\s*,\s*"(?<name>[^"\\]+)"\s*,\s*"(?<label>[^"\\]+)"\s*,\s*(?<chord>.+?)\s*\),?\s*$'
$rows = [System.Collections.Generic.List[object]]::new()
$closed = $false
for ($i = $listStart; $i -lt $keyMapLines.Count; $i++) {
    $text = $keyMapLines[$i]
    $lineNo = $i + 1
    if ($text -match '^\s*\]\s*;?\s*$') {
        $closed = $true
        break
    }

    if ($text.Trim() -eq '') {
        continue
    }

    if ($text -notmatch $rowPattern) {
        Stop-Row $lineNo $text 'cannot read this row'
    }

    $command = $Matches['command']
    $place = $Matches['place']
    $name = $Matches['name']
    $label = $Matches['label']
    $chord = $Matches['chord'].Trim()
    if ($commandNames -cnotcontains $command) {
        Stop-Row $lineNo $text "unknown command KeyCommand.$command"
    }

    if (-not $placeNames.Contains($place)) {
        Stop-Row $lineNo $text "unknown place KeyPlace.$place"
    }

    $keyText = Get-KeyText -Command $command -Chord $chord -Line $lineNo -Text $text
    $entry = $label + ' (`' + $name + '`, ' + $keyText + ')'
    $rows.Add([pscustomobject]@{ Command = $command; Place = $place; Entry = $entry })
}

if (-not $closed) {
    Stop-WithError(("{0}:{1}: KeyCommands.List has no closing ];" -f $keyMapName, $listLine))
}

if ($rows.Count -eq 0) {
    Stop-WithError("$keyMapName`: KeyCommands.List has no rows")
}

$tableRows = [System.Collections.Specialized.OrderedDictionary]::new()
foreach ($row in $rows) {
    if (-not $tableRows.Contains($row.Place)) {
        $tableRows[$row.Place] = [System.Collections.Generic.List[string]]::new()
    }

    $tableRows[$row.Place].Add($row.Entry)
}

$tableLines = [System.Collections.Generic.List[string]]::new()
$tableLines.Add('| Place | Commands (setting name, default) |')
$tableLines.Add('|---|---|')
foreach ($place in $tableRows.Keys) {
    $tableLines.Add('| ' + $placeNames[$place] + ' | ' + ($tableRows[$place] -join ', ') + ' |')
}

if (-not (Test-Path -LiteralPath $planPath -PathType Leaf)) {
    Stop-WithError("missing $planName")
}

$text = [IO.File]::ReadAllText($planPath)
$text = $text.Replace("`r`n", "`n").Replace("`r", "`n")
$lines = $text -split "`n"
$starts = @()
$ends = @()
for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i].Trim() -eq $startMarker) {
        $starts += $i
    }

    if ($lines[$i].Trim() -eq $endMarker) {
        $ends += $i
    }
}

if ($starts.Count -ne 1) {
    Stop-WithError("${planName}: expected one '$startMarker' line, found $($starts.Count)")
}

if ($ends.Count -ne 1) {
    Stop-WithError("${planName}: expected one '$endMarker' line, found $($ends.Count)")
}

if ($ends[0] -le $starts[0]) {
    Stop-WithError("${planName}: '$endMarker' must come after '$startMarker'")
}

$newLines = [System.Collections.Generic.List[string]]::new()
for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($i -eq $starts[0]) {
        $newLines.Add($startMarker)
        foreach ($line in $tableLines) {
            $newLines.Add($line)
        }

        $i = $ends[0]
        $newLines.Add($endMarker)
        continue
    }

    $newLines.Add($lines[$i])
}

$newText = $newLines -join "`n"
if ($newText -ceq $text) {
    Write-Output ("{0} key table is current: {1} commands in {2} place rows." -f $planName, $rows.Count, $tableRows.Count)
    exit 0
}

[IO.File]::WriteAllText($planPath, $newText, [Text.UTF8Encoding]::new($false))
Write-Output ("{0} key table written: {1} commands in {2} place rows." -f $planName, $rows.Count, $tableRows.Count)
