#!/usr/bin/env pwsh
# build.ps1 - test, publish, and put Ssh.App.exe in this folder.
#
#   .\build.ps1              # dotnet test (live tests need the WSL fixture), then publish
#   .\build.ps1 -NoTest      # publish only
#   .\build.ps1 -Acceptance        # then 27 UI acceptance tests (~2 min, opens windows)
#   .\build.ps1 -Acceptance -Full  # all 39, with the 12 long-running core tests (~4 min)
#
# The exe is self-contained single-file win-x64 (see README "Publish" for why
# IncludeAllContentForSelfExtract is required on .NET 11 WPF).
param(
    [switch]$NoTest,
    [switch]$Acceptance,
    [switch]$Full
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

# SSH.NET with the Kerberos patch, built once into external/sshnet/packages.
& (Join-Path $PSScriptRoot 'external\sshnet\build.ps1')

if (-not $NoTest) {
    # Acceptance tests run after publishing, against the exe that ships.
    Remove-Item Env:SSH_ACCEPTANCE -ErrorAction SilentlyContinue
    dotnet test ssh.slnx -c Release
    if ($LASTEXITCODE -ne 0) { throw "dotnet test failed ($LASTEXITCODE)" }
}

$publish = Join-Path $PSScriptRoot 'artifacts\publish'
dotnet publish src\Ssh.App\Ssh.App.csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true `
    -p:DebugType=None -p:DebugSymbols=false -o $publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

$exes = @(Get-ChildItem $publish -Filter *.exe)
if ($exes.Count -ne 1) { throw "expected exactly one exe in $publish, found $($exes.Count)" }

$target = Join-Path $PSScriptRoot 'Ssh.App.exe'
Copy-Item $exes[0].FullName $target -Force
# A Low-integrity label (sandboxed checkout) stops the single-file bundle from
# extracting to %TEMP%; see TOOLING.md.
icacls $target /setintegritylevel Medium | Out-Null
if ($LASTEXITCODE -ne 0) { throw "icacls could not set Medium integrity on $target ($LASTEXITCODE)" }

$size = (Get-Item $target).Length
Write-Host ("built {0} ({1:N0} bytes, {2:N1} MiB)" -f $target, $size, ($size / 1MB))

if ($Acceptance) {
    $env:SSH_ACCEPTANCE = '1'
    $env:SSH_ACCEPTANCE_EXE = $target
    try {
        # The long-running core tests (host keys, key types, pixels, flood, five
        # tabs, ...) are TestCategory=Regression and run only with -Full.
        $filter = if ($Full) { 'TestCategory=Acceptance' } else { 'TestCategory=Acceptance&TestCategory!=Regression' }
        dotnet test tests\Ssh.Tests\Ssh.Tests.csproj -c Release --filter $filter
        if ($LASTEXITCODE -ne 0) { throw "acceptance tests failed ($LASTEXITCODE)" }
    }
    finally {
        Remove-Item Env:SSH_ACCEPTANCE, Env:SSH_ACCEPTANCE_EXE -ErrorAction SilentlyContinue
    }
}
