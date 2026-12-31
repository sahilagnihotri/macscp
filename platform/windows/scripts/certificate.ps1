#requires -Version 7
<#
.SYNOPSIS
  Finds or creates the self-signed code signing certificate "CN=MacSCP" and returns its thumbprint.
  The private key stays in the user's own store and cannot be exported. It is not made trusted.
  New-SelfSignedCertificate itself also puts a public copy into the user's list of intermediate certificates (CurrentUser\CA).
  That list grants no trust: Windows still reports the signatures as made by an unknown publisher.
.EXAMPLE
  scripts/certificate.ps1                          returns the thumbprint
  scripts/certificate.ps1 -Export MacSCP.cer       also writes the public part to that file
#>
param([string]$Export)
$ErrorActionPreference = 'Stop'

# A month of margin, so that a build never uses a certificate that is about to end.
$usable = {
    Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
        Where-Object { $_.Subject -eq 'CN=MacSCP' -and $_.Issuer -eq 'CN=MacSCP' -and $_.HasPrivateKey -and $_.NotBefore -le (Get-Date) -and $_.NotAfter -gt (Get-Date).AddDays(30) } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
}
$certificate = & $usable
if (-not $certificate) {
    New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=MacSCP' -CertStoreLocation Cert:\CurrentUser\My -HashAlgorithm SHA256 `
        -KeyAlgorithm RSA -KeyLength 3072 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(5) | Out-Null
    $certificate = & $usable
    if (-not $certificate) { throw 'The certificate was created but is not in Cert:\CurrentUser\My.' }
    Write-Host "New certificate $($certificate.Thumbprint), valid until $($certificate.NotAfter.ToString('yyyy-MM-dd'))."
}
if ($Export) {
    # RawData is the public certificate only.
    [IO.File]::WriteAllBytes($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Export), $certificate.RawData)
}
$certificate.Thumbprint
