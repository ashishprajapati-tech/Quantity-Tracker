<#
.SYNOPSIS
  Creates a private certificate authority (CA) for the plant LAN and an HTTPS server certificate signed by it.

.DESCRIPTION
  Phones, tablets and PCs must trust the server's HTTPS certificate, otherwise browsers show warnings and refuse secure
  cookies. A self-made CA is the standard way to do this on a closed LAN without a public domain name:

    1. This script creates the CA (10 years) and a server certificate (397 days) for the given host names / IP addresses.
    2. Install-Server.ps1 uses the server certificate (PFX).
    3. The CA certificate (QuantityTracker-LAN-CA.crt) is installed ONCE on every operator device and admin PC
       (see docs/HOSTING_GUIDE.md). It contains no private key and is safe to distribute.

  Outputs (in -OutputDir, default .\certs):
    QuantityTracker-LAN-CA.crt     public CA certificate, for devices (DER, accepted by Android, iOS, Windows)
    QuantityTracker-LAN-CA.pfx     CA WITH private key, protected by -CaPassword. Keep it offline (USB in a safe):
                                   needed only to issue the next server certificate. Never copy it to devices.
    server.pfx                     server certificate + key, protected by -ServerPfxPassword, for Install-Server.ps1

  The CA private key is removed from the Windows certificate store at the end; the CA public certificate is added to
  this PC's Trusted Root store so local browsers and the desktop dashboard trust the server.

.EXAMPLE
  $ca  = Read-Host -AsSecureString 'Password for the CA key file'
  $pfx = Read-Host -AsSecureString 'Password for server.pfx'
  .\New-ServerCertificate.ps1 -HostNames qt-server,qt-server.plant.local -IpAddresses 192.168.10.5 -CaPassword $ca -ServerPfxPassword $pfx

.EXAMPLE
  # renew only the server certificate next year, with the existing CA
  .\New-ServerCertificate.ps1 -HostNames qt-server -IpAddresses 192.168.10.5 -ExistingCaPfx .\certs\QuantityTracker-LAN-CA.pfx -CaPassword $ca -ServerPfxPassword $pfx
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string[]]$HostNames,
    [string[]]$IpAddresses = @(),
    [Parameter(Mandatory)] [Security.SecureString]$CaPassword,
    [Parameter(Mandatory)] [Security.SecureString]$ServerPfxPassword,
    [string]$OutputDir = (Join-Path (Get-Location) 'certs'),
    [string]$ExistingCaPfx,
    [string]$CaName = 'Quantity Tracker LAN CA',
    [int]$ServerValidityDays = 397
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$names = @($HostNames) + @('localhost') | Where-Object { $_ } | Select-Object -Unique
$ips = @($IpAddresses) + @('127.0.0.1') | Where-Object { $_ } | Select-Object -Unique
foreach ($ip in $ips) { [void][Net.IPAddress]::Parse($ip) }

# ---------------------------------------------------------------- CA
if ($ExistingCaPfx) {
    Write-Host "Using existing CA from $ExistingCaPfx" -ForegroundColor Cyan
    $ca = Import-PfxCertificate -FilePath $ExistingCaPfx -Password $CaPassword -CertStoreLocation Cert:\LocalMachine\My -Exportable
} else {
    Write-Host "Creating CA '$CaName'" -ForegroundColor Cyan
    $ca = New-SelfSignedCertificate -Subject "CN=$CaName, O=Quantity Tracker" -FriendlyName $CaName `
        -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy Exportable `
        -KeyUsage CertSign, CRLSign, DigitalSignature -KeyUsageProperty Sign `
        -TextExtension @('2.5.29.19={critical}{text}ca=1&pathlength=0') `
        -NotAfter (Get-Date).AddYears(10) -CertStoreLocation Cert:\LocalMachine\My
    Export-PfxCertificate -Cert $ca -FilePath (Join-Path $OutputDir 'QuantityTracker-LAN-CA.pfx') -Password $CaPassword | Out-Null
}
Export-Certificate -Cert $ca -FilePath (Join-Path $OutputDir 'QuantityTracker-LAN-CA.crt') -Type CERT | Out-Null

# ---------------------------------------------------------------- server certificate
$san = (@($names | ForEach-Object { "DNS=$_" }) + @($ips | ForEach-Object { "IPAddress=$_" })) -join '&'
Write-Host "Creating server certificate for: $($names -join ', '), $($ips -join ', ')" -ForegroundColor Cyan
$server = New-SelfSignedCertificate -Subject "CN=$($names[0])" -FriendlyName 'Quantity Tracker Server' `
    -Signer $ca -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 -KeyExportPolicy Exportable `
    -KeyUsage DigitalSignature, KeyEncipherment `
    -TextExtension @("2.5.29.17={text}$san", '2.5.29.37={text}1.3.6.1.5.5.7.3.1', '2.5.29.19={text}ca=0') `
    -NotAfter (Get-Date).AddDays($ServerValidityDays) -CertStoreLocation Cert:\LocalMachine\My
$serverPfx = Join-Path $OutputDir 'server.pfx'
Export-PfxCertificate -Cert $server -FilePath $serverPfx -Password $ServerPfxPassword -ChainOption BuildChain | Out-Null

# ---------------------------------------------------------------- trust on this PC, then remove private keys from the store
$rootStore = New-Object Security.Cryptography.X509Certificates.X509Store('Root', 'LocalMachine')
$rootStore.Open('ReadWrite')
$public = New-Object Security.Cryptography.X509Certificates.X509Certificate2(, $ca.RawData)
$rootStore.Add($public)
$rootStore.Close()
Remove-Item -Path "Cert:\LocalMachine\My\$($server.Thumbprint)" -DeleteKey
Remove-Item -Path "Cert:\LocalMachine\My\$($ca.Thumbprint)" -DeleteKey

Write-Host ''
Write-Host 'Done.' -ForegroundColor Green
Write-Host "  CA for devices      : $(Join-Path $OutputDir 'QuantityTracker-LAN-CA.crt')   (thumbprint $($ca.Thumbprint))"
Write-Host "  Server certificate  : $serverPfx   (thumbprint $($server.Thumbprint), expires $($server.NotAfter.ToString('yyyy-MM-dd')))"
if (-not $ExistingCaPfx) { Write-Host "  CA private key file : $(Join-Path $OutputDir 'QuantityTracker-LAN-CA.pfx')  -> move to offline storage now" -ForegroundColor Yellow }
Write-Host '  Next: .\Install-Server.ps1 -PfxPath' $serverPfx
