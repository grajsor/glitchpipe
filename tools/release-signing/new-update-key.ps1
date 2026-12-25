#!/usr/bin/env pwsh
# new-update-key.ps1 - makes the release signing key pair (PLAN.md Updates).
# The private key stays on this PC: glitchpipe-update.key is a PKCS#8 file,
# encrypted with the passphrase, or plain when the passphrase is empty (so
# sign-release.ps1 can run unattended); glitchpipe-update.pub holds the base64
# SubjectPublicKeyInfo.
[CmdletBinding()]
param(
    [string]$Folder,
    [System.Security.SecureString]$Passphrase
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'ci\infra.ps1')
if (-not $Folder) {
    $Folder = Split-Path -Parent (Get-InfraFile)
}

# .NET has a current folder of its own: "." is the one the prompt shows.
$Folder = $PSCmdlet.GetUnresolvedProviderPathFromPSPath($Folder)
$keyPath = Join-Path $Folder 'glitchpipe-update.key'
$pubPath = Join-Path $Folder 'glitchpipe-update.pub'
if ((Test-Path -LiteralPath $keyPath) -or (Test-Path -LiteralPath $pubPath)) {
    Write-Error "a signing key already exists in $Folder; refusing to write over it"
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

if ($null -eq $Passphrase) {
    $first = Read-Host -Prompt 'passphrase (empty for none)' -AsSecureString
    $second = Read-Host -Prompt 'passphrase again' -AsSecureString
    $a = ConvertFrom-Secure $first
    $b = ConvertFrom-Secure $second
    try {
        if ($a -cne $b) {
            Write-Error 'the passphrases differ'
            exit 1
        }
    }
    finally {
        $a = $null
        $b = $null
    }

    $Passphrase = $first
}

New-Item -ItemType Directory -Path $Folder -Force | Out-Null
$password = ConvertFrom-Secure $Passphrase
$ecdsa = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    $pbe = [System.Security.Cryptography.PbeParameters]::new(
        [System.Security.Cryptography.PbeEncryptionAlgorithm]::Aes256Cbc,
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        600000)
    $privatePem = if ($password.Length -eq 0) {
        $ecdsa.ExportPkcs8PrivateKeyPem()
    }
    else {
        $ecdsa.ExportEncryptedPkcs8PrivateKeyPem($password, $pbe)
    }
    $publicKey = [Convert]::ToBase64String($ecdsa.ExportSubjectPublicKeyInfo())
    $utf8 = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($keyPath, $privatePem, $utf8)
    [System.IO.File]::WriteAllText($pubPath, $publicKey + "`n", $utf8)
}
finally {
    $password = $null
    $ecdsa.Dispose()
}

Write-Host ''
Write-Host "the private key is $keyPath"
if ($Passphrase.Length -eq 0) {
    Write-Host "no passphrase: $keyPath is not encrypted; anyone who can read it can sign a release"
}

Write-Host $publicKey
Write-Host ''
Write-Host 'this is the public half: add it to the list in src/Ssh.App/UpdateKey.cs (and, for the key'
Write-Host 'the signing Pi is to hold, to PUBLIC_KEYS in tools/release-signing/pi-signer/glitchpipe-signer.py)'
