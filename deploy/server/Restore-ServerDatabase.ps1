<#
.SYNOPSIS
  Restores the server database from a backup file.

.DESCRIPTION
  1. Checks that the backup is a readable SQLite database (PRAGMA-free check: SQLite file header).
  2. Stops the service (graceful: admitted submissions are committed and acknowledged first).
  3. Places the backup next to the database as "<db>.pending-restore".
  4. Starts the service. At start-up the server keeps the current database as Backups\pre-restore_<time>.db,
     swaps in the backup, migrates it if it is older, and continues the FCFS sequence after the highest number ever
     issued (so numbers handed out after the backup was taken are never reused).

  Entries committed after the backup was taken are NOT in the restored database. They remain in the pre-restore copy.

.EXAMPLE
  .\Restore-ServerDatabase.ps1 -BackupFile 'C:\ProgramData\QuantityTracker\Server\Backups\quantitytracker_20261219-020000.db'
#>
#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory)] [string]$BackupFile,
    [string]$DataDir = (Join-Path $env:ProgramData 'QuantityTracker\Server'),
    [string]$ServiceName = 'QuantityTrackerServer',
    [int]$Port = 5443
)
$ErrorActionPreference = 'Stop'
$backup = (Resolve-Path $BackupFile).Path
$header = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($backup)[0..15])
if ($header -ne "SQLite format 3`0") { throw "$backup is not a SQLite database." }

$db = Join-Path $DataDir 'Data\quantitytracker.db'
if (-not $PSCmdlet.ShouldProcess($db, "Replace with $backup (the current database is kept as a pre-restore copy)")) { return }

Write-Host "Stopping $ServiceName" -ForegroundColor Cyan
Stop-Service -Name $ServiceName
(Get-Service $ServiceName).WaitForStatus('Stopped', '00:01:00')

Copy-Item $backup "$db.pending-restore" -Force
Write-Host "Starting $ServiceName (the restore is applied at start-up)" -ForegroundColor Cyan
Start-Service -Name $ServiceName

$health = $null
for ($i = 0; $i -lt 30 -and -not $health; $i++) {
    Start-Sleep -Seconds 1
    try { $health = Invoke-RestMethod -Uri "https://localhost:$Port/health/ready" -UseBasicParsing } catch { }
}
if (-not $health -or -not $health.database) { throw "The server did not become ready. See $DataDir\Logs." }
if (Test-Path "$db.pending-restore") { throw 'The restore was not applied (pending file still present). See the server log.' }
Write-Host "Restored. Last FCFS sequence is now $($health.lastSequence). Operators who were logged in after the backup must log in again;" -ForegroundColor Green
Write-Host "sessions that exist in the backup are still active (release them in the admin console if needed)."
