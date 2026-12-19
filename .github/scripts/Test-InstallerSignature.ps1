[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [Parameter(Mandatory, ParameterSetName = 'Pfx')][string]$ExpectedThumbprint,
    [Parameter(Mandatory, ParameterSetName = 'PublicTrust')]
    [ValidateNotNullOrWhiteSpace()][string]$ExpectedPublisherSubject
)
$ErrorActionPreference = 'Stop'
$signature = Get-AuthenticodeSignature -LiteralPath $Path
$publicTrust = $PSCmdlet.ParameterSetName -eq 'PublicTrust'
if ($publicTrust) {
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
        -not $signature.TimeStamperCertificate) {
        throw 'Installer must have a trusted embedded Authenticode signature and timestamp.'
    }
    if ($signature.SignerCertificate.Subject -ne $ExpectedPublisherSubject) {
        throw 'Installer signing certificate does not match the expected publisher.'
    }
    $ExpectedThumbprint = $signature.SignerCertificate.Thumbprint
}
if (-not $signature.SignerCertificate -or
    $signature.SignerCertificate.Thumbprint -ne $ExpectedThumbprint -or
    $signature.Status -eq 'HashMismatch') {
    throw 'Installer is unsigned, has been modified, or was signed by a different certificate.'
}
Add-Type -AssemblyName System.Reflection.Metadata
Add-Type -AssemblyName System.Security.Cryptography.Pkcs
$stream = [IO.File]::OpenRead((Resolve-Path -LiteralPath $Path).Path)
$pe = $null
try {
    $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
    $directory = $pe.PEHeaders.PEHeader.CertificateTableDirectory
    if ($directory.Size -lt 8) { throw 'Installer has no embedded signature.' }
    $stream.Position = $directory.RelativeVirtualAddress
    $reader = [IO.BinaryReader]::new($stream, [Text.Encoding]::UTF8, $true)
    try {
        $length = $reader.ReadUInt32()
        $revision = $reader.ReadUInt16()
        $type = $reader.ReadUInt16()
        if ($length -lt 8 -or $length -gt $directory.Size -or $revision -ne 0x200 -or $type -ne 2) {
            throw 'Invalid installer signature record.'
        }
        $cms = [Security.Cryptography.Pkcs.SignedCms]::new()
        $cms.Decode($reader.ReadBytes($length - 8))
    }
    finally { $reader.Dispose() }
    # Verify the embedded cryptographic signature without requiring public-CA chain trust.
    $cms.CheckSignature($true)
    if ($cms.SignerInfos.Count -ne 1 -or $cms.SignerInfos[0].Certificate.Thumbprint -ne $ExpectedThumbprint) {
        throw 'Installer signature does not match the supplied signing certificate.'
    }
    if ($publicTrust) {
        $signer = $cms.SignerInfos[0]
        if ($signer.DigestAlgorithm.Value -ne '2.16.840.1.101.3.4.2.1' -or
            '1.3.6.1.4.1.311.3.3.1' -notin $signer.UnsignedAttributes.Oid.Value) {
            throw 'Installer signature must use SHA-256 with an RFC 3161 timestamp.'
        }
    }
}
finally {
    if ($pe) { $pe.Dispose() }
    $stream.Dispose()
}
Write-Output 'Installer signature matches the supplied signing certificate.'
