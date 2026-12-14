#Requires -Version 7.0
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$public = Join-Path (Split-Path $PSScriptRoot) 'security/skopka.cer'
if (Test-Path -LiteralPath $public) { throw 'Public certificate already exists. Review key rotation before replacing it.' }
$subject = 'CN=Skopka'
$store = 'Cert:\CurrentUser\My'
if (Get-ChildItem $store -CodeSigningCert | Where-Object Subject -eq $subject) {
    throw 'Skopka already exists in CurrentUser\My. Export only the public certificate after verifying its fingerprint.'
}
New-Item -ItemType Directory -Force (Split-Path $public) | Out-Null
$options = @{
    Subject = $subject
    FriendlyName = 'Skopka Authenticode (TPM)'
    CertStoreLocation = $store
    Type = 'CodeSigningCert'
    Provider = 'Microsoft Platform Crypto Provider'
    KeyExportPolicy = 'NonExportable'
    KeyAlgorithm = 'RSA'
    KeyLength = 2048
    KeyUsage = 'DigitalSignature'
    KeyUsageProperty = 'Sign'
    HashAlgorithm = 'SHA256'
    NotAfter = (Get-Date).AddYears(3)
}
$cert = New-SelfSignedCertificate @options
$key = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
try {
    if ($key.Key.Provider.Provider -ne $options.Provider -or $key.Key.ExportPolicy -ne 0) {
        throw 'Unexpected key provider or export policy'
    }
    $stream = [IO.File]::Open($public, [IO.FileMode]::CreateNew)
    try { $stream.Write($cert.RawData) } finally { $stream.Dispose() }
    $cert | Select-Object Subject,Thumbprint,NotAfter
    $key.Key | Select-Object Provider,ExportPolicy,KeyUsage
    Get-FileHash $public -Algorithm SHA256
} finally { $key.Dispose() }
