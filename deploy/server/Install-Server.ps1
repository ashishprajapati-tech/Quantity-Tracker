<#
.SYNOPSIS
  Installs (or upgrades) the Quantity Tracker server as a Windows service on the plant server PC.

.DESCRIPTION
  - Copies the published server (build\publish.ps1 -Server) to -InstallDir. On upgrade the service is stopped first,
    the data folder is never touched, and the database is migrated automatically at start-up (a backup is taken first
    when -BackupBeforeUpgrade is set, which is the default).
  - Runs as the least-privileged virtual account "NT SERVICE\<ServiceName>", start type Automatic, restarted by the
    Service Control Manager after a crash (5 s, 10 s, 60 s).
  - Data (database, backups, logs, certificate) lives in -DataDir (default %ProgramData%\QuantityTracker\Server),
    readable only by the service account and Administrators.
  - Opens TCP -Port in Windows Firewall for the Private/Domain profiles and the local subnet only. The database is
    a file - no database port exists to expose.
  - Creates the first administrator account when none exists (password asked interactively, never logged).

.EXAMPLE
  $pfx = Read-Host -AsSecureString 'server.pfx password'
  .\Install-Server.ps1 -PublishDir ..\..\artifacts\publish\server-win-x64 -PfxPath .\certs\server.pfx -PfxPassword $pfx -AdminUser supervisor
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$PublishDir,
    [Parameter(Mandatory)] [string]$PfxPath,
    [Parameter(Mandatory)] [Security.SecureString]$PfxPassword,
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'QuantityTracker Server'),
    [string]$DataDir = (Join-Path $env:ProgramData 'QuantityTracker\Server'),
    [int]$Port = 5443,
    [string]$ServiceName = 'QuantityTrackerServer',
    [string]$AdminUser = 'admin',
    [string[]]$AllowedNetworks,
    [bool]$BackupBeforeUpgrade = $true
)
$ErrorActionPreference = 'Stop'
$exeName = 'QuantityTracker.Server.exe'
if (-not (Test-Path (Join-Path $PublishDir $exeName))) { throw "$exeName not found in $PublishDir. Run build\publish.ps1 -Server first." }

# validate the certificate and its password before touching anything
$plainPfxPassword = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($PfxPassword))
$cert = New-Object Security.Cryptography.X509Certificates.X509Certificate2((Resolve-Path $PfxPath).Path, $plainPfxPassword)
if (-not $cert.HasPrivateKey) { throw 'The PFX has no private key.' }
if ($cert.NotAfter -lt (Get-Date).AddDays(30)) { Write-Warning "The server certificate expires on $($cert.NotAfter.ToString('yyyy-MM-dd'))." }

# ---------------------------------------------------------------- stop an existing installation
$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Upgrading: stopping service $ServiceName (graceful: admitted submissions are committed first)" -ForegroundColor Cyan
    if ($existing.Status -ne 'Stopped') { Stop-Service -Name $ServiceName; (Get-Service $ServiceName).WaitForStatus('Stopped', '00:01:00') }
    $db = Join-Path $DataDir 'Data\quantitytracker.db'
    if ($BackupBeforeUpgrade -and (Test-Path $db)) {
        $bk = Join-Path $DataDir ("Backups\pre-upgrade_{0:yyyyMMdd-HHmmss}.db" -f (Get-Date))
        New-Item -ItemType Directory -Force -Path (Split-Path $bk) | Out-Null
        Copy-Item $db $bk
        foreach ($s in '-wal', '-shm') { if (Test-Path "$db$s") { Copy-Item "$db$s" "$bk$s" } }
        Write-Host "  database copied to $bk"
    }
}

# ---------------------------------------------------------------- files
Write-Host "Installing to $InstallDir" -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
& robocopy $PublishDir $InstallDir /MIR /NFL /NDL /NJH /NJS /NP /XF appsettings.Production.json | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE)" }

foreach ($d in @($DataDir, (Join-Path $DataDir 'certs'))) { New-Item -ItemType Directory -Force -Path $d | Out-Null }
$certTarget = Join-Path $DataDir 'certs\server.pfx'
$certSource = (Resolve-Path $PfxPath).Path
if ((Test-Path $certTarget) -and ((Resolve-Path $certTarget).Path -eq $certSource)) { Write-Host '  certificate already in place' }
else { Copy-Item $certSource $certTarget -Force }

# ---------------------------------------------------------------- service (created before the ACLs: the virtual account SID must exist)
$exe = Join-Path $InstallDir $exeName
if (-not $existing) {
    New-Service -Name $ServiceName -BinaryPathName "`"$exe`"" -DisplayName 'Quantity Tracker Server' `
        -Description 'Central FCFS quantity submission server (HTTPS + SignalR) for operator devices and dashboards.' -StartupType Automatic | Out-Null
}
& sc.exe config $ServiceName obj= "NT SERVICE\$ServiceName" start= auto | Out-Null
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/60000 | Out-Null
& sc.exe failureflag $ServiceName 1 | Out-Null
$account = "NT SERVICE\$ServiceName"

# ---------------------------------------------------------------- configuration (contains the PFX password: ACL-restricted)
# An existing file is merged, not replaced: settings an administrator added (AllowedNetworks, backup location, ...) are kept.
$settingsPath = Join-Path $InstallDir 'appsettings.Production.json'
$backupSettings = Join-Path $DataDir 'appsettings.Production.json.previous'
if (-not (Test-Path $settingsPath) -and (Test-Path $backupSettings)) { Copy-Item $backupSettings $settingsPath }
$cfg = if (Test-Path $settingsPath) { Get-Content $settingsPath -Raw | ConvertFrom-Json } else { New-Object PSObject }
function Set-Prop($obj, [string]$name, $value) {
    if ($obj.PSObject.Properties[$name]) { $obj.$name = $value } else { $obj | Add-Member -NotePropertyName $name -NotePropertyValue $value }
}
Set-Prop $cfg 'Urls' "https://0.0.0.0:$Port"
Set-Prop $cfg 'Kestrel' ([PSCustomObject]@{ Certificates = [PSCustomObject]@{ Default = [PSCustomObject]@{ Path = $certTarget; Password = $plainPfxPassword } } })
if (-not $cfg.PSObject.Properties['QuantityTracker']) { Set-Prop $cfg 'QuantityTracker' (New-Object PSObject) }
Set-Prop $cfg.QuantityTracker 'DataDirectory' $DataDir
Set-Prop $cfg.QuantityTracker 'Simulation' $false
if ($AllowedNetworks) { Set-Prop $cfg.QuantityTracker 'AllowedNetworks' $AllowedNetworks }
$cfg | ConvertTo-Json -Depth 8 | Set-Content -Path $settingsPath -Encoding UTF8
Copy-Item $settingsPath $backupSettings -Force   # survives an uninstall/reinstall of the program folder
$plainPfxPassword = $null

function Set-PrivateAcl([string]$path, [string]$serviceRights) {
    $acl = New-Object Security.AccessControl.DirectorySecurity
    if (-not (Test-Path $path -PathType Container)) { $acl = New-Object Security.AccessControl.FileSecurity }
    $acl.SetAccessRuleProtection($true, $false)
    $inherit = if ($acl -is [Security.AccessControl.DirectorySecurity]) { 'ContainerInherit,ObjectInherit' } else { 'None' }
    foreach ($who in @('BUILTIN\Administrators', 'NT AUTHORITY\SYSTEM')) {
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($who, 'FullControl', $inherit, 'None', 'Allow')))
    }
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($account, $serviceRights, $inherit, 'None', 'Allow')))
    Set-Acl -Path $path -AclObject $acl
}
Set-PrivateAcl $DataDir 'Modify'
Set-PrivateAcl $settingsPath 'Read'

# ---------------------------------------------------------------- firewall: local subnet, private/domain networks only
$rule = "Quantity Tracker Server (HTTPS $Port)"
Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName $rule -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow `
    -Profile Domain, Private -RemoteAddress LocalSubnet -Program $exe | Out-Null
Write-Host "Firewall: TCP $Port open for the local subnet (Domain/Private profiles). Make sure the plant network is not marked 'Public'."

# ---------------------------------------------------------------- first administrator
# The CLI runs as the current administrator from the install folder, so it reads appsettings.Production.json
# (same data folder as the service). Files it creates inherit the data-folder ACL.
Push-Location $InstallDir
$pw = Read-Host -AsSecureString "Password for administrator '$AdminUser' (min. 10 characters; leave empty to skip if it already exists)"
$plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($pw))
if ($plain) {
    $plain | & $exe create-admin $AdminUser --password-stdin --role Administrator
    if ($LASTEXITCODE -ne 0) { Write-Warning "Administrator '$AdminUser' was not created (it may already exist). Use: $exeName reset-admin-password $AdminUser" }
}
$plain = $null
Pop-Location

# ---------------------------------------------------------------- start and verify
Start-Service -Name $ServiceName
$ok = $false
for ($i = 0; $i -lt 30 -and -not $ok; $i++) {
    Start-Sleep -Seconds 1
    try { $ok = (Invoke-RestMethod -Uri "https://localhost:$Port/health/ready" -UseBasicParsing).database } catch { }
}
if (-not $ok) { throw "The service did not become ready. See $DataDir\Logs and the Windows event log." }
Write-Host ''
Write-Host "Quantity Tracker server is running." -ForegroundColor Green
Write-Host "  Operators : https://$($cert.GetNameInfo('DnsName', $false)):$Port/"
Write-Host "  Admin     : https://$($cert.GetNameInfo('DnsName', $false)):$Port/admin/"
Write-Host "  Data      : $DataDir"
