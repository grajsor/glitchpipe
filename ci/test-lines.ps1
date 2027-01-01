# test-lines.ps1 - the numbered test lines of a CI run. Dot-sourced by build.ps1
# and ci/github/tests.ps1, so that both sides look the same.

# Each test's line says when it finished and how far the run is,
# "13:02:11 [015/075]: Passed <name> [1 s]". The [n s] is the test method's own
# time; the gap between two clock times also holds its setup and cleanup (app
# start, fixture, dispose). Lines that are not a test's pass through.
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
