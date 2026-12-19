<#
.SYNOPSIS
  Removes the Quantity Tracker server service, its firewall rule and program files. The data folder (database,
  backups, logs, certificate) is KEPT unless -RemoveData is given.
#>
#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'QuantityTracker Server'),
    [string]$DataDir = (Join-Path $env:ProgramData 'QuantityTracker\Server'),
    [string]$ServiceName = 'QuantityTrackerServer',
    [switch]$RemoveData
)
$ErrorActionPreference = 'Stop'
if (-not $PSCmdlet.ShouldProcess($ServiceName, 'Stop and remove the service')) { return }

if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    Stop-Service -Name $ServiceName -ErrorAction SilentlyContinue
    & sc.exe delete $ServiceName | Out-Null
}
Get-NetFirewallRule -DisplayName 'Quantity Tracker Server (HTTPS *' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
if (Test-Path $InstallDir) { Remove-Item -Recurse -Force $InstallDir }
if ($RemoveData -and $PSCmdlet.ShouldProcess($DataDir, 'DELETE the database, backups and logs')) { Remove-Item -Recurse -Force $DataDir }
elseif (Test-Path $DataDir) { Write-Host "Data kept in $DataDir" }
Write-Host 'Server removed.' -ForegroundColor Green
