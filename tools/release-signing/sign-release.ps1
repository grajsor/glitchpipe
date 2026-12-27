#!/usr/bin/env pwsh
# sign-release.ps1 - signs a published release's exe with the key made by
# new-update-key.ps1 and uploads GlitchPipe-<tag>.exe.sig and, for the same
# file under its old name, Ssh.App-<tag>.exe.sig (PLAN.md Updates).
# -Sha256 is the hash of the exe that was built, from the release run's log
# ("sha256 of the exe: ...") or your own build: only that file is signed,
# not whatever stands on the release's page. -File signs a file you have instead.
# With -NoUpload it writes <exe>.sig beside the file and touches no network.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Tag,
    [string]$Sha256,
    [string]$Folder,
    [System.Security.SecureString]$Passphrase,
    [string]$File,
    [switch]$NoUpload
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$ProgressPreference = 'SilentlyContinue'
. (Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'ci\infra.ps1')
if (-not $Folder) {
    $Folder = Split-Path -Parent (Get-InfraFile)
}

$ApiBase = 'https://scm.safehex.se/api/v1/repos/bmr/shh'
$TokenFile = ''

if ($Tag -notmatch '^\d{6}\.\d+$') {
    Write-Error "bad tag '$Tag': YYMMDD.N"
    exit 1
}

function ConvertFrom-Secure([System.Security.SecureString]$Value) {
    $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($Value)
    try {
        [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
    }
    finally {
        [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
    }
}

function Get-Release([string]$Token) {
    $headers = @{}
    if ($Token) {
        $headers.Authorization = "token $Token"
    }

    try {
        return Invoke-RestMethod -Uri "$ApiBase/releases/tags/$Tag" -Headers $headers
    }
    catch {
        $all = @(Invoke-RestMethod -Uri "$ApiBase/releases?limit=50" -Headers $headers)
        $found = $all | Where-Object { $_.tag_name -eq $Tag } | Select-Object -First 1
        if ($null -eq $found) {
            throw "release $Tag not found"
        }

        return $found
    }
}

function Find-Asset($Release, [string]$Name) {
    @($Release.assets) | Where-Object { $_.name -eq $Name } | Select-Object -First 1
}

# The release's exe under its name and its old one; a release from before the new name has only that.
function Get-ExeName($Release) {
    "GlitchPipe-$Tag.exe", "Ssh.App-$Tag.exe" | Where-Object { Find-Asset $Release $_ }
}

function Read-Token {
    if (-not (Test-Path -LiteralPath $TokenFile)) {
        Write-Error "missing $TokenFile"
        exit 1
    }

    foreach ($line in Get-Content -LiteralPath $TokenFile) {
        if ($line -match '^\s*Release token:\s*(\S.*?)\s*$') {
            return $Matches[1]
        }
    }

    Write-Error "no 'Release token:' line in $TokenFile"
    exit 1
}

if (-not $File) {
    if ($Sha256 -notmatch '^[0-9a-fA-F]{64}$') {
        Write-Error "which file? -Sha256 <the hash of the exe that was built, from the release run's log>"
        exit 1
    }

    $release = Get-Release ''
    # The old name is attached last: without it the release is not whole.
    $lastName = "Ssh.App-$Tag.exe"
    if ($null -eq (Find-Asset $release $lastName) -or $null -eq (Find-Asset $release "$lastName.sha256")) {
        Write-Error "release $Tag has no $lastName and $lastName.sha256"
        exit 1
    }

    $downloadDir = Join-Path ([System.IO.Path]::GetTempPath()) "glitchpipe-sign-$Tag"
    New-Item -ItemType Directory -Path $downloadDir -Force | Out-Null
    foreach ($assetName in Get-ExeName $release) {
        $shaAsset = Find-Asset $release "$assetName.sha256"
        if ($null -eq $shaAsset) {
            Write-Error "release $Tag has no $assetName.sha256"
            exit 1
        }

        $File = Join-Path $downloadDir $assetName
        $shaFile = Join-Path $downloadDir "$assetName.sha256"
        Invoke-WebRequest -Uri (Find-Asset $release $assetName).browser_download_url -OutFile $File
        Invoke-WebRequest -Uri $shaAsset.browser_download_url -OutFile $shaFile
        $expected = (((Get-Content -LiteralPath $shaFile -Raw).Trim() -split '\s+')[0]).ToLowerInvariant()
        $actualDownload = (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualDownload -ne $expected) {
            Write-Error "SHA-256 mismatch: $assetName is $actualDownload but its .sha256 says $expected"
            exit 1
        }

        # Every exe on the page gets the signature, so every one must be the file that was built.
        if ($actualDownload -ne $Sha256) {
            Write-Error "$assetName is $actualDownload, not the $($Sha256.ToLowerInvariant()) that was built; signing nothing"
            exit 1
        }
    }
}

if (-not (Test-Path -LiteralPath $File)) {
    Write-Error "no file to sign at $File"
    exit 1
}

# .NET has a current folder of its own: the file hashed must be the one signed.
$File = (Resolve-Path -LiteralPath $File).ProviderPath

$hash = (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash.ToLowerInvariant()
if ($Sha256 -and $hash -ne $Sha256) {
    Write-Error "$(Split-Path -Leaf $File) is $hash, not the $($Sha256.ToLowerInvariant()) that was built; signing nothing"
    exit 1
}

$version = ''
try {
    $version = (Get-Item -LiteralPath $File).VersionInfo.ProductVersion
}
catch {
    $version = ''
}

if (-not $version) {
    $version = 'unknown'
}

Write-Host "sha256: $hash"
Write-Host "version: $version"

$keyPath = Join-Path $Folder 'glitchpipe-update.key'
if (-not (Test-Path -LiteralPath $keyPath)) {
    Write-Error "no signing key at $keyPath; run new-update-key.ps1 first"
    exit 1
}

# A key made with an empty passphrase is plain PKCS#8: no passphrase is
# asked, so signing can run unattended.
$pem = Get-Content -LiteralPath $keyPath -Raw
$encrypted = $pem -match '(?s)-----BEGIN ENCRYPTED PRIVATE KEY-----(.*?)-----END ENCRYPTED PRIVATE KEY-----'
if (-not $encrypted -and $pem -notmatch '(?s)-----BEGIN PRIVATE KEY-----(.*?)-----END PRIVATE KEY-----') {
    Write-Error "$keyPath is not a PKCS#8 key"
    exit 1
}

$keyBytes = [Convert]::FromBase64String(($Matches[1] -replace '\s', ''))
$password = $null
if ($encrypted) {
    if ($null -eq $Passphrase) {
        $Passphrase = Read-Host -Prompt 'passphrase' -AsSecureString
    }

    $password = ConvertFrom-Secure $Passphrase
}

$ecdsa = [System.Security.Cryptography.ECDsa]::Create()
try {
    try {
        $read = 0
        if ($encrypted) {
            $ecdsa.ImportEncryptedPkcs8PrivateKey($password, $keyBytes, [ref]$read)
        }
        else {
            $ecdsa.ImportPkcs8PrivateKey($keyBytes, [ref]$read)
        }
    }
    catch {
        Write-Error "could not read ${keyPath}: wrong passphrase or not a PKCS#8 key"
        exit 1
    }

    $bytes = [System.IO.File]::ReadAllBytes($File)
    $signature = $ecdsa.SignData(
        $bytes,
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence)
    $signatureBase64 = [Convert]::ToBase64String($signature)
}
finally {
    $password = $null
    $ecdsa.Dispose()
}

$utf8 = [System.Text.UTF8Encoding]::new($false)
if ($NoUpload) {
    $sigPath = "$File.sig"
    [System.IO.File]::WriteAllText($sigPath, $signatureBase64 + "`n", $utf8)
    Write-Host "wrote $sigPath"
    exit 0
}

$TokenFile = Get-InfraValue 'TOKEN_FILE'
$token = Read-Token
$release = Get-Release $token
$exeNames = @(Get-ExeName $release)
if ($exeNames.Count -eq 0) {
    Write-Error "release $Tag has no exe"
    exit 1
}

$unsigned = @($exeNames | Where-Object { $null -eq (Find-Asset $release "$_.sig") })
if ($unsigned.Count -eq 0) {
    Write-Error "release $Tag is already signed"
    exit 1
}

$sigTemp = Join-Path ([System.IO.Path]::GetTempPath()) ("glitchpipe-sign-" + [System.Guid]::NewGuid().ToString('N') + ".sig")
[System.IO.File]::WriteAllText($sigTemp, $signatureBase64, $utf8)
try {
    foreach ($assetName in $unsigned) {
        Invoke-RestMethod -Method Post `
            -Uri "$ApiBase/releases/$($release.id)/assets?name=$assetName.sig" `
            -Headers @{ Authorization = "token $token" } `
            -Form @{ attachment = Get-Item -LiteralPath $sigTemp } | Out-Null
        Write-Host "uploaded $assetName.sig"
    }
}
finally {
    Remove-Item -LiteralPath $sigTemp -ErrorAction SilentlyContinue
}
