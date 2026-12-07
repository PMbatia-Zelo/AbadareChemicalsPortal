<#
.SYNOPSIS
  Schedules the nightly database backup (01:30 Nairobi time) and gives SQL Server and the task the rights they need.
  Run once as Administrator after the database exists; run again any time to change the time or the copy folder.

.PARAMETER CopyTo
  Optional off-server copy: a folder synced by OneDrive (or any share). Each nightly backup is verified, zipped and
  copied there; copies older than -CopyKeepDays are removed.

.EXAMPLE
  .\03-schedule-backup.ps1 -DatabaseName AbadareRecon -CopyTo 'C:\Users\Administrator\OneDrive - Abadare\Recon Portal backups'
#>
#Requires -RunAsAdministrator
param(
    [string] $DatabaseName = 'AbadareRecon',
    [string] $Instance = 'localhost\SQLEXPRESS',
    [string] $CopyTo = '',
    [int] $KeepDays = 14,
    [int] $CopyKeepDays = 30,
    [string] $At = '01:30'
)
$ErrorActionPreference = 'Stop'
Import-Module SqlServer

# SQL Server's own service account writes the .bak files.
$sqlService = 'NT Service\MSSQL$' + ($Instance.Split('\')[-1])
New-Item -ItemType Directory -Force -Path 'C:\AbadareRecon\backups' | Out-Null
if ($CopyTo) {
    New-Item -ItemType Directory -Force -Path $CopyTo | Out-Null
    icacls $CopyTo /grant 'SYSTEM:(OI)(CI)M' /Q | Out-Null   # the task (SYSTEM) writes the copies
}
icacls 'C:\AbadareRecon\backups' /grant "${sqlService}:(OI)(CI)M" /Q | Out-Null

# The task runs as SYSTEM, which may back up this database and nothing more.
Invoke-Sqlcmd -ServerInstance $Instance -TrustServerCertificate -Query @"
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'NT AUTHORITY\SYSTEM')
    CREATE LOGIN [NT AUTHORITY\SYSTEM] FROM WINDOWS;
USE [$DatabaseName];
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'NT AUTHORITY\SYSTEM')
    CREATE USER [NT AUTHORITY\SYSTEM] FOR LOGIN [NT AUTHORITY\SYSTEM];
ALTER ROLE db_backupoperator ADD MEMBER [NT AUTHORITY\SYSTEM];
USE [master];
-- RESTORE VERIFYONLY (the nightly check that the backup is readable) needs CREATE DATABASE permission.
GRANT CREATE ANY DATABASE TO [NT AUTHORITY\SYSTEM];
"@

$script = Join-Path $PSScriptRoot 'backup-database.ps1'
$action = New-ScheduledTaskAction -Execute 'powershell.exe' `
    -Argument ("-NoProfile -ExecutionPolicy Bypass -File `"$script`" -DatabaseName $DatabaseName -Instance `"$Instance`" -KeepDays $KeepDays -CopyKeepDays $CopyKeepDays" + $(if ($CopyTo) { " -CopyTo `"$CopyTo`"" } else { '' }))
$trigger = New-ScheduledTaskTrigger -Daily -At $At
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
Register-ScheduledTask -TaskName "Abadare Recon backup ($DatabaseName)" -Action $action -Trigger $trigger -Principal $principal -Force | Out-Null

Write-Host "Nightly backup scheduled for $DatabaseName at $At$(if ($CopyTo) { ", copy to $CopyTo" }). Running one now to check..." -ForegroundColor Cyan
Start-ScheduledTask -TaskName "Abadare Recon backup ($DatabaseName)"
do { Start-Sleep -Seconds 5 } while ((Get-ScheduledTask -TaskName "Abadare Recon backup ($DatabaseName)").State -eq 'Running')
$info = Get-ScheduledTaskInfo -TaskName "Abadare Recon backup ($DatabaseName)"
Write-Host ("Last run result: {0} (0 = success)" -f $info.LastTaskResult)
Get-Content 'C:\AbadareRecon\backups\backup-log.txt' -Tail 3
if ($CopyTo) { Get-ChildItem $CopyTo -Filter "$DatabaseName*.zip" | Sort-Object LastWriteTime -Descending | Select-Object -First 1 Name, Length, LastWriteTime }
