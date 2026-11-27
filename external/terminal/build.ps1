#!/usr/bin/env pwsh
# external/terminal/build.ps1 - build Microsoft's terminal control from a pinned
# microsoft/terminal release with fkshh.patch: the native
# Microsoft.Terminal.Control.dll (the VT parser and renderer) and the managed
# WPF wrapper Microsoft.Terminal.Wpf.dll, into external/terminal/bin, with
# their SHA-256 sums in external/terminal/bin/SHA256SUMS.
#
# The two DLLs are COMMITTED and Ssh.App.csproj references them directly: a
# normal build never runs this script, and no build machine needs the C++
# tools. Run it only to move to a new Microsoft release (check-updates.ps1 says
# when) or to change fkshh.patch; then run the suite and commit bin/ with the
# new $Tag/$Commit here.
#
# What the patch adds to the native DLL (four exports; nothing upstream
# changes behaviour):
#   FkshhSetHistorySize(lines)            history for terminals created after the call (was a literal 9001)
#   FkshhSetWordDelimiters(term, chars)   the core's word delimiters (the WPF control never set them)
#   FkshhSetSnapOnInput(term, bool)       the core's scroll-to-bottom on typing
#   FkshhGetSelection(term)               the selection, read without clearing it
#
# Needs: Visual Studio 2026 (18) with the C++ desktop tools, "C++ Universal
# Windows Platform tools" (Microsoft.VisualStudio.ComponentGroup.UWP.VC) and
# Windows SDK 10.0.26100; the .NET SDK; network access to GitHub, Microsoft's
# terminal package feed (pkgs.dev.azure.com/shine-oss) and nuget.org. About
# three minutes from scratch. See TOOLING.md.
#
#   .\external\terminal\build.ps1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# The pin: Microsoft's latest stable release when this was built.
$Tag = 'v1.25.3131.0'
$Commit = 'f88b209f1e57e1d8ca35977260c3cddacccaeb31'   # tag v1.25.3131.0

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$bin = Join-Path $PSScriptRoot 'bin'
$source = Join-Path $repo 'artifacts\terminal-src'

function Fail([string] $text) { throw "external/terminal: $text" }

# --- the tools ---------------------------------------------------------------
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { Fail 'Visual Studio is not installed (no vswhere.exe)' }
$vs = & $vswhere -latest -products * -version '[18.0,19.0)' -requires Microsoft.VisualStudio.ComponentGroup.UWP.VC -property installationPath
if (-not $vs) { Fail 'needs Visual Studio 2026 with "C++ Universal Windows Platform tools" (Microsoft.VisualStudio.ComponentGroup.UWP.VC)' }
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

    # --- the native control ---
    # Newer compilers than Microsoft's build machines warn about a few things in
    # upstream code (C4706, C4245, C4456); upstream builds with warnings as
    # errors. /WX- keeps them warnings without touching the source.
    $env:_CL_ = '/WX-'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $props = @('/p:Configuration=Release', '/p:Platform=x64', "/p:SolutionDir=$source\", "/p:OpenConsoleDir=$source\", '/nodeReuse:false', '/m', '/nologo', '/v:m')
    # The ITerminalHandoff interface header the control includes is generated
    # by the proxy project, which the full solution would build first.
    & $msbuild src\host\proxy\Host.Proxy.vcxproj @props
    if ($LASTEXITCODE -ne 0) { Fail "Host.Proxy failed to build ($LASTEXITCODE)" }
    & $msbuild src\cascadia\TerminalControl\dll\TerminalControl.vcxproj @props
    if ($LASTEXITCODE -ne 0) { Fail "TerminalControl failed to build ($LASTEXITCODE)" }

    # --- the managed wrapper ---
    # net8.0-windows only (the app is .NET 11); not strong-named (.NET Core
    # ignores strong names, and upstream only delay-signs with Microsoft's key).
    $wpf = 'src\cascadia\WpfTerminalControl\WpfTerminalControl.csproj'
    dotnet restore $wpf --configfile NuGet.Config -p:TargetFrameworks=net8.0-windows | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "the WPF wrapper's restore failed ($LASTEXITCODE)" }
    dotnet build $wpf -c Release --no-restore -nologo -v:m -p:TargetFrameworks=net8.0-windows -p:SignAssembly=false
    if ($LASTEXITCODE -ne 0) { Fail "the WPF wrapper failed to build ($LASTEXITCODE)" }
}
finally {
    Remove-Item Env:\_CL_ -ErrorAction SilentlyContinue
    Pop-Location
}

$native = Join-Path $source 'bin\x64\Release\Microsoft.Terminal.Control\Microsoft.Terminal.Control.dll'
$managed = Join-Path $source 'bin\AnyCPU\Release\WpfTerminalControl\net8.0-windows\Microsoft.Terminal.Wpf.dll'
foreach ($file in $native, $managed) {
    if (-not (Test-Path $file)) { Fail "the build produced no $file" }
}

# --- into the repository ---------------------------------------------------------
New-Item -ItemType Directory $bin -Force | Out-Null
Copy-Item $native, $managed $bin -Force
# The tests check that the DLLs the app ships are these (TerminalBridgeTests).
$sums = foreach ($name in 'Microsoft.Terminal.Control.dll', 'Microsoft.Terminal.Wpf.dll') {
    '{0}  {1}' -f (Get-FileHash (Join-Path $bin $name) -Algorithm SHA256).Hash.ToLowerInvariant(), $name
}
Set-Content -LiteralPath (Join-Path $bin 'SHA256SUMS') -Value ($sums -join "`n") -Encoding ascii
Write-Output "built microsoft/terminal $Tag with fkshh.patch into $bin"
$sums | ForEach-Object { Write-Output "  $_" }
