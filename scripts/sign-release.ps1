#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string[]]$Path,
    [switch]$VerifyOnly,
    [string]$SignTool
)
$ErrorActionPreference = 'Stop'
$pin = '67D9962EFBF36DCD790420D2C64CC9FF97A7248C2E9C4D0B779C56334234D664'
$public = Join-Path (Split-Path $PSScriptRoot) 'security/skopka.cer'
if ((Get-FileHash -LiteralPath $public).Hash -ne $pin) { throw 'Unexpected Skopka certificate' }
if (!$VerifyOnly) {
    $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Where-Object { $_.GetCertHashString('SHA256') -eq $pin }
    if (!$cert.HasPrivateKey -or $cert.NotAfter -le (Get-Date) -or $cert.NotBefore -gt (Get-Date)) {
        throw 'Skopka signing key missing or certificate expired. Only use -Unsigned for test packages.'
    }
    if (!$SignTool) {
        $SignTool = Get-ChildItem (Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10\bin\*\x64\signtool.exe') |
            Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
    if (!$SignTool -or (Get-AuthenticodeSignature -LiteralPath $SignTool).Status -ne 'Valid') { throw 'Install Windows SDK SignTool' }
}

# Check the pinned Authenticode signature even on machines that do not trust this self-signed issuer.
# For Studio's single-signature PE files only. Reject trailing data or another certificate table layout.
function Test-StudioSignature([string]$file) {
    $auth = Get-AuthenticodeSignature -LiteralPath $file
    if (!$auth.SignerCertificate -or $auth.SignerCertificate.GetCertHashString('SHA256') -ne $pin -or
        $auth.Status -in 'HashMismatch','NotSigned','NotSupportedFileFormat' -or !$auth.TimeStamperCertificate) {
        throw "Unexpected signer or missing timestamp: $file ($($auth.Status))"
    }
    $pe = [IO.File]::ReadAllBytes($file)
    $optional = [BitConverter]::ToInt32($pe,60) + 24
    $checksum = $optional + 64
    $directory = $optional + $(switch ([BitConverter]::ToUInt16($pe,$optional)) {
        267 {128}
        523 {144}
        default {throw 'Invalid PE header'}
    })
    $offset = [BitConverter]::ToInt32($pe,$directory)
    $length = [BitConverter]::ToInt32($pe,$directory+4)
    if ($offset -lt $directory+8 -or $offset+$length -ne $pe.Length -or
        [BitConverter]::ToInt32($pe,$offset) -ne $length) { throw "Unexpected PE signature layout: $file" }
    $cms = [System.Security.Cryptography.Pkcs.SignedCms]::new()
    $cms.Decode([byte[]]$pe[($offset+8)..($pe.Length-1)])
    $cms.CheckSignature($true)
    if ($cms.SignerInfos.Count -ne 1 -or $cms.SignerInfos[0].Certificate.GetCertHashString('SHA256') -ne $pin -or
        $cms.ContentInfo.ContentType.Value -ne '1.3.6.1.4.1.311.2.1.4') { throw 'Unexpected Authenticode content' }
    $reader = [System.Formats.Asn1.AsnReader]::new($cms.ContentInfo.Content, 'BER').ReadSequence()
    $null = $reader.ReadEncodedValue()
    $digest = $reader.ReadSequence()
    if ($digest.ReadSequence().ReadObjectIdentifier() -ne '2.16.840.1.101.3.4.2.1') { throw 'Expected SHA-256' }
    $hash = [Security.Cryptography.IncrementalHash]::CreateHash('SHA256')
    try {
        $hash.AppendData($pe,0,$checksum)
        $hash.AppendData($pe,($checksum+4),($directory-$checksum-4))
        $hash.AppendData($pe,($directory+8),($offset-$directory-8))
        if ([Convert]::ToHexString($hash.GetHashAndReset()) -ne [Convert]::ToHexString($digest.ReadOctetString())) {
            throw "Signed content changed: $file"
        }
    } finally { $hash.Dispose() }
    Write-Host "Verified Skopka SHA-256 signature: $file (Windows trust: $($auth.Status))"
}

foreach ($item in $Path) {
    $file = (Get-Item -LiteralPath $item).FullName
    if (!$VerifyOnly) {
        if ((Split-Path $file -Leaf) -notmatch '^(Skopka\.Studio\.(exe|dll)|Skopka-Studio-win-(x64|arm64)-Setup\.exe)$') {
            throw 'Only Studio application and installer files may be signed'
        }
        & $SignTool sign /s My /sha1 $cert.Thumbprint /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 $file
        if ($LASTEXITCODE) {throw "SignTool failed: $file"}
    }
    Test-StudioSignature $file
}
