#!/usr/bin/env pwsh
# external/terminal/build.ps1 - build Microsoft's terminal control from a pinned
# microsoft/terminal release with fkshh.patch: the native
# Microsoft.Terminal.Control.dll (the VT parser and renderer) and the managed
# WPF wrapper Microsoft.Terminal.Wpf.dll, plus ConPTY's conpty.dll and the
# OpenConsole.exe it starts (the local tab's pseudo console), into
# external/terminal/bin, with their SHA-256 sums in
# external/terminal/bin/SHA256SUMS.
#
# The four files are COMMITTED and terminal.props ships them directly: a
# normal build never runs this script, and no build machine needs the C++
# tools. Run it only to move to a new Microsoft release (check-updates.ps1 says
# when) or to change fkshh.patch; then run the suite and commit bin/ with the
# new $Tag/$Commit here.
#
# Apart from what it adds, the patch changes upstream's code in four ways:
# - ROW::_init is kept out of line, because MSVC 14.52 otherwise puts AVX
#   outside its check (see "no AVX outside its check" below).
# - One write has limits (PLAN.md 6), as the terminal is locked until it ends:
#   262,144 characters of macro text, 4 million repeated letters (REP), and as
#   much copying and drawing as takes a fraction of a second; the rest is left
#   out. What was slow without need is faster. OpenConsole.exe has the same
#   (AdaptDispatch and the text buffer are shared). Listed in TOOLING.md, "The
#   terminal patch's limits".
# - The WPF host does what Windows Terminal's own control does (the wheel, the
#   mouse outside the window, a drag's letters, OSC 52, failed drawing, input
#   methods, NUL).
#   Listed in TOOLING.md, "What the terminal patch changes in the WPF host".
# - The terminal core keeps the whole history when the terminal gets narrower,
#   and moves the find highlights with the text. Listed in the same table.
#
# What the patch adds to the native DLL (eighteen exports), and the FkshhPgd
# link option below:
#   FkshhSetHistorySize(lines)            history for terminals created after the call (was a literal 9001)
#   FkshhSetWordDelimiters(term, chars)   the core's word delimiters (the WPF control never set them)
#   FkshhSetSnapOnInput(term, bool)       the core's scroll-to-bottom on typing
#   FkshhGetSelection(term)               the selection, read without clearing it
#   FkshhSearch(term, text, …, scroll)    find, a text or a pattern: ControlCore::Search's highlights and current match, scrolled to if asked
#   FkshhGetSearchRows(term, rows, …)     the rows the matches begin in, for the marks on the scroll bar
#   FkshhClearSearch(term)                end a find, selecting nothing
#   FkshhSelectAll(term)                  select the whole buffer
#   FkshhMarkText(term, bool)             the core's mark mode: text is marked with the keyboard, and no key is sent
#   FkshhMarkKey(term, vkey)              a key for that mode; says whether it was one of its own and whether it is still on
#   FkshhSetFont(term, family, size, dpi) the font alone, for the WPF wrapper's SetFont: a program's colours and cursor stay
#   FkshhSetUrlDetection(term, bool)      detect plain-text URLs (OSC 8 links are always known)
#   FkshhGetHyperlinkAt(term, col, row)   the link at a visible cell, or null
#   FkshhSetHoveredCell(term, col, row)   underline the link under the pointer, as Windows Terminal does on hover
#   FkshhGetPatternScans(term)            how often the URL patterns were rebuilt (the test seam)
#   FkshhSetKeywords(term, spec)          colour keywords (words, ICU regexes) while drawing, the text unchanged
#   FkshhGetKeywordSpans(term)            the keyword spans the next frame paints (the test seam)
#   FkshhGetKeywordScans(term, which)     how many plain or regex keyword scans were made (the test seam)
#
# The control is linked with Microsoft's PGO profile for the release branch
# ($PgoDatabase below, pinned by SHA-256), as Microsoft's own build is.
#
# Needs: Visual Studio 2026 (18) with the C++ desktop tools and "C++ Universal
# Windows Platform tools" — either the Visual Studio component
# (Microsoft.VisualStudio.ComponentGroup.UWP.VC) or the Build Tools one
# (Microsoft.VisualStudio.ComponentGroup.UWP.BuildTools) — and Windows SDK
# 10.0.26100; the .NET SDK; network access to GitHub, Microsoft's terminal
# package feed (pkgs.dev.azure.com/shine-oss) and nuget.org (the WPF wrapper's
# restore takes the .NET 8 targeting packs from nuget.org). About three
# minutes from scratch. See TOOLING.md.
#
#   .\external\terminal\build.ps1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# The pin: Microsoft's latest stable release when this was built.
$Tag = 'v1.25.3551.0'
$Commit = 'b0ed9a1e1dbf715edf6f9188882cea3901037a51'   # tag v1.25.3551.0

# Microsoft's profile-guided optimisation data for that release branch: the
# same .pgd its official build links Microsoft.Terminal.Control.dll with, from
# the public feed the restore already uses. Pinned by version and SHA-256 (the
# upstream helper would pick "the latest for the branch", which can move).
# Without it the DLL is about 17 % slower on plain output and 29 % on colour
# (TerminalNativeTests.Native_output_throughput, documentation/BENCHMARKS.md).
$PgoDatabase = '1.25.0-2609260059-release-1-25'
$PgoSha256 = 'b22b8d138e14f33c9e1bc934f06727304067967b1898f199c1902cb9c9aa07a6'

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$bin = Join-Path $PSScriptRoot 'bin'
$source = Join-Path $repo 'artifacts\terminal-src'

function Fail([string] $text) { throw "external/terminal: $text" }

# --- the tools ---------------------------------------------------------------
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { Fail 'Visual Studio is not installed (no vswhere.exe)' }
$vs = & $vswhere -latest -products * -version '[18.0,19.0)' -requiresAny -requires Microsoft.VisualStudio.ComponentGroup.UWP.VC Microsoft.VisualStudio.ComponentGroup.UWP.BuildTools -property installationPath
if (-not $vs) { Fail 'needs Visual Studio 2026 with "C++ Universal Windows Platform tools": Microsoft.VisualStudio.ComponentGroup.UWP.VC (Visual Studio) or Microsoft.VisualStudio.ComponentGroup.UWP.BuildTools (Build Tools)' }
if (-not (Test-Path "${env:ProgramFiles(x86)}\Windows Kits\10\Include\10.0.26100.0")) {
    Fail 'needs Windows SDK 10.0.26100 (Microsoft.VisualStudio.Component.Windows11SDK.26100)'
}
$msbuild = Join-Path $vs 'MSBuild\Current\Bin\amd64\MSBuild.exe'

# --- the source ----------------------------------------------------------------
if (Test-Path $source) { Remove-Item -LiteralPath $source -Recurse -Force }
New-Item -ItemType Directory $source | Out-Null
Push-Location $source
try {
    git -c init.defaultBranch=main init -q
    git config core.longpaths true
    git config core.autocrlf false
    git fetch -q --depth 1 https://github.com/microsoft/terminal.git $Commit
    if ($LASTEXITCODE -ne 0) { Fail "git fetch of microsoft/terminal $Commit failed ($LASTEXITCODE)" }
    git checkout -q FETCH_HEAD
    if ($LASTEXITCODE -ne 0) { Fail "git checkout failed ($LASTEXITCODE)" }
    git apply --whitespace=nowarn (Join-Path $PSScriptRoot 'fkshh.patch')
    if ($LASTEXITCODE -ne 0) { Fail "fkshh.patch does not apply to $Tag ($LASTEXITCODE)" }

    # The repo's own NuGet.Config only: NuGet would otherwise also read this
    # repository's, whose packageSourceMapping sends everything to nuget.org.
    & .\dep\nuget\nuget.exe restore dep\nuget\packages.config -NonInteractive -ConfigFile NuGet.Config -PackagesDirectory packages | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "NuGet restore failed ($LASTEXITCODE)" }

    # --- the PGO database ---
    $feed = Invoke-RestMethod -TimeoutSec 60 'https://pkgs.dev.azure.com/shine-oss/terminal/_packaging/TerminalDependencies%40Local/nuget/v3/index.json'
    $flat = ($feed.resources | Where-Object { $_.'@type' -like 'PackageBaseAddress*' } | Select-Object -First 1).'@id'
    if (-not $flat) { Fail 'the terminal feed has no package base address' }
    $pgoId = 'microsoft.internal.windows.terminal.pgodatabase'
    $pgoPackage = Join-Path $source "$pgoId.$PgoDatabase.nupkg"
    Invoke-WebRequest -TimeoutSec 300 "$flat$pgoId/$PgoDatabase/$pgoId.$PgoDatabase.nupkg" -OutFile $pgoPackage
    $pgoHash = (Get-FileHash $pgoPackage -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($pgoHash -ne $PgoSha256) { Fail "the PGO database $PgoDatabase has SHA-256 $pgoHash, not the pinned $PgoSha256" }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $pgd = Join-Path $source 'Microsoft.Terminal.Control.pgd'
    $zip = [IO.Compression.ZipFile]::OpenRead($pgoPackage)
    try {
        $entry = $zip.Entries | Where-Object FullName -eq 'tools/x64/Microsoft.Terminal.Control.pgd'
        if (-not $entry) { Fail "the PGO database $PgoDatabase has no tools/x64/Microsoft.Terminal.Control.pgd" }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $pgd, $true)
    }
    finally {
        $zip.Dispose()
    }

    # --- the native control ---
    # Newer compilers than Microsoft's build machines warn about a few things in
    # upstream code (C4706, C4245, C4456); upstream builds with warnings as
    # errors. /WX- keeps them warnings without touching the source.
    # The files are public: the names of source files in them and the place of
    # their .pdb go without this folder's path.
    $env:_CL_ = "/WX- /d1trimfile:`"$source`""
    $env:_LINK_ = '/PDBALTPATH:%_PDB%'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $props = @('/p:Configuration=Release', '/p:Platform=x64', "/p:SolutionDir=$source\", "/p:OpenConsoleDir=$source\", '/nodeReuse:false', '/m', '/nologo', '/v:m')
    # The ITerminalHandoff interface header the control includes is generated
    # by the proxy project, which the full solution would build first.
    & $msbuild src\host\proxy\Host.Proxy.vcxproj @props
    if ($LASTEXITCODE -ne 0) { Fail "Host.Proxy failed to build ($LASTEXITCODE)" }
    # The profile goes to this DLL's link only (the patch's FkshhPgd property
    # in TerminalControl.vcxproj), as upstream's PGO helper passes it; the
    # helper would also query git and NuGet itself (see the pin above).
    # Release already links with /LTCG. The linker's summary must show the
    # profile was used, or the DLL would quietly be the slow one.
    $controlLog = @(& $msbuild src\cascadia\TerminalControl\dll\TerminalControl.vcxproj @props "/p:FkshhPgd=$pgd" 2>&1)
    $controlExit = $LASTEXITCODE
    $controlLog | Select-Object -Last 15 | ForEach-Object { Write-Output $_ }
    if ($controlExit -ne 0) { Fail "TerminalControl failed to build ($controlExit)" }
    $used = $controlLog | Select-String -Pattern '([\d.]+)%\) were optimized using profile data' | Select-Object -Last 1
    if (-not $used -or [double]$used.Matches[0].Groups[1].Value -lt 90) {
        Fail "the control was not linked with its PGO profile (the linker's summary: $(if ($used) { $used.Line.Trim() } else { 'none' }))"
    }

    # --- ConPTY: conpty.dll and the OpenConsole.exe it starts beside itself ---
    # The local tab's pseudo console (PLAN.md 3.15). Windows' own copy redraws
    # the screen on a resize and moves some sequences ahead of their text; this
    # release's passes the program's output through. Of fkshh.patch
    # OpenConsole.exe has the limits of one write (above); it also compiles the
    # keyword hook in the shared renderer, which only the terminal core implements,
    # and find's patterns in the text buffer, which only the control asks for.
    & $msbuild src\winconpty\dll\winconptydll.vcxproj @props
    if ($LASTEXITCODE -ne 0) { Fail "conpty.dll failed to build ($LASTEXITCODE)" }
    & $msbuild src\host\exe\Host.EXE.vcxproj @props
    if ($LASTEXITCODE -ne 0) { Fail "OpenConsole.exe failed to build ($LASTEXITCODE)" }

    # --- the managed wrapper ---
    # net8.0-windows only (the app is .NET 11); not strong-named (.NET Core
    # ignores strong names, and upstream only delay-signs with Microsoft's key).
    $wpf = 'src\cascadia\WpfTerminalControl\WpfTerminalControl.csproj'
    # The terminal's feed carries no .NET 8 targeting packs, and the app is .NET 11,
    # so this restore takes them from nuget.org as a second source: the config's own
    # sources stay, and nuget.org is added for this restore only.
    [xml]$feedConfig = Get-Content -LiteralPath 'NuGet.Config'
    $feedSources = @(foreach ($feed in @($feedConfig.configuration.packageSources.add)) { '--source'; $feed.value })
    dotnet restore $wpf --configfile NuGet.Config @feedSources --source https://api.nuget.org/v3/index.json -p:TargetFrameworks=net8.0-windows | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "the WPF wrapper's restore failed ($LASTEXITCODE)" }
    dotnet build $wpf -c Release --no-restore -nologo -v:m -p:TargetFrameworks=net8.0-windows -p:SignAssembly=false "-p:PathMap=$source=/_/terminal"
    if ($LASTEXITCODE -ne 0) { Fail "the WPF wrapper failed to build ($LASTEXITCODE)" }
}
finally {
    Remove-Item Env:\_CL_, Env:\_LINK_ -ErrorAction SilentlyContinue
    Pop-Location
}

$native = Join-Path $source 'bin\x64\Release\Microsoft.Terminal.Control\Microsoft.Terminal.Control.dll'
$managed = Join-Path $source 'bin\AnyCPU\Release\WpfTerminalControl\net8.0-windows\Microsoft.Terminal.Wpf.dll'
$conpty = Join-Path $source 'bin\x64\Release\conpty.dll'
$openConsole = Join-Path $source 'bin\x64\Release\OpenConsole.exe'
foreach ($file in $native, $managed, $conpty, $openConsole) {
    if (-not (Test-Path $file)) { Fail "the build produced no $file" }
}

# --- no AVX outside its check ----------------------------------------------------
# MSVC 14.52 zeroes the variables of a function that inlines AVX2 code with AVX
# too, before the check of the processor (microsoft/terminal#21082): the line
# feed crashed on a processor without AVX until the patch kept ROW::_init out of
# line. So AVX (a VEX or EVEX prefix) may stand only in the functions below, which
# check first or are called behind a check. Code after a function's closing int 3
# may be another function's cold part, which dumpbin does not name. memcpy always
# has AVX: not seeing it there means no names (no .pdb), not a clean file.
# A function's jump tables stand behind its code, and dumpbin reads them as
# instructions too: an address that begins with 62, C4 or C5 is no AVX.
function Test-JumpTable([string[]] $listing, [string] $function, [string] $line) {
    # The function's bytes from its first line to the one after this.
    $at = [array]::IndexOf($listing, $line)
    $label = [array]::LastIndexOf($listing, "${function}:", $at)
    if ($label -lt 0 -or $listing[$label + 1] -notmatch '^  ([0-9A-F]{16}): ') { return $false }
    $start = [Convert]::ToInt64($Matches[1], 16)
    $hex = foreach ($row in $listing[($label + 1)..($at + 3)]) { if ($row -match '^  (?:[0-9A-F]{16}:|                 )((?: [0-9A-F]{2}){1,6})(?: |$)') { $Matches[1].Trim().Split(' ') } else { break } }
    # A table is at least two addresses in a row, four bytes each, counted from the image's base, of code further up in
    # the same function. This line is in one if its first byte is.
    $address = [Convert]::ToInt64($line.Substring(2, 16), 16)
    $entry = $address - $address % 4 - $start
    $inside = foreach ($offset in ($entry - 4), $entry, ($entry + 4)) {
        if ($offset -lt 0 -or $offset + 4 -gt @($hex).Count) { $false; continue }
        $target = ($start -band -bnot 0xFFFFFFFL) + [Convert]::ToInt64(-join $hex[($offset + 3)..$offset], 16)
        $target -ge $start -and $target -lt $start + $offset
    }
    return $inside[1] -and ($inside[0] -or $inside[2])
}
$dumpbin = Get-Item "$vs\VC\Tools\MSVC\*\bin\Hostx64\x64\dumpbin.exe" | Select-Object -Last 1
$checked = '^(\?_init@ROW@@AEAAXXZ|memcpy|memset|wmemchr|wmemcmp|__std_\w+|`anonymous namespace''::_[A-Z].*)$'
foreach ($file in $native, $conpty, $openConsole) {
    $function = 'code without a name'
    $named = $false
    $listing = & $dumpbin /nologo /disasm $file
    $listed = $LASTEXITCODE
    switch -Regex -CaseSensitive ($listing) {
        '^(\S.*):$' { $function = $Matches[1] }
        '^  [0-9A-F]{16}: CC ' { $function = $function -replace '^(?!code )', 'code after ' }
        '^  [0-9A-F]{16}: ((26|2E|36|3E|64|65|67) )*(C4|C5|62) ' {
            if ($function -ceq 'memcpy') { $named = $true }
            if ($function -cnotmatch $checked -and -not (Test-JumpTable $listing $function $_)) { Fail "$(Split-Path $file -Leaf) has AVX outside the functions known to check for it, in ${function}: $($_.Trim())" }
        }
    }
    if ($listed -ne 0 -or -not $named) { Fail "dumpbin did not name the functions of $file (exit $listed; is its .pdb there?)" }
}

# --- into the repository ---------------------------------------------------------
New-Item -ItemType Directory $bin -Force | Out-Null
Copy-Item $native, $managed, $conpty, $openConsole $bin -Force
# The tests check that the files the app ships are these (TerminalBridgeTests).
$sums = foreach ($name in 'Microsoft.Terminal.Control.dll', 'Microsoft.Terminal.Wpf.dll', 'conpty.dll', 'OpenConsole.exe') {
    '{0}  {1}' -f (Get-FileHash (Join-Path $bin $name) -Algorithm SHA256).Hash.ToLowerInvariant(), $name
}
Set-Content -LiteralPath (Join-Path $bin 'SHA256SUMS') -Value ($sums -join "`n") -Encoding ascii
# And what they were built from: the repository's build.ps1 compares it with $Commit and the patch.
$patchHash = (Get-FileHash (Join-Path $PSScriptRoot 'fkshh.patch') -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath (Join-Path $bin 'BUILT-FROM') -Value "$Commit  microsoft/terminal`n$patchHash  fkshh.patch" -Encoding ascii
Write-Output "built microsoft/terminal $Tag with fkshh.patch into $bin"
$sums | ForEach-Object { Write-Output "  $_" }

# --- the source goes, the symbols stay ----------------------------------------------
# The build leaves over 12 GB, fetched and built anew every time; after a failed one
# it stays, to look into. A crash dump of these files can be read only with their .pdb.
$symbols = Join-Path $repo 'artifacts\terminal-symbols'
$pdbs = $native, $managed, $conpty, $openConsole | ForEach-Object { [IO.Path]::ChangeExtension($_, '.pdb') }
try {
    New-Item -ItemType Directory $symbols -Force | Out-Null
    Copy-Item -LiteralPath $pdbs $symbols -Force -ErrorAction Stop
    Copy-Item (Join-Path $bin 'SHA256SUMS') $symbols -Force -ErrorAction Stop
    Remove-Item -LiteralPath $source -Recurse -Force -ErrorAction Stop
    Write-Output "their symbols: $symbols"
}
catch { Write-Warning "could not save the symbols to $symbols and remove $source ($($_.Exception.Message))" }
