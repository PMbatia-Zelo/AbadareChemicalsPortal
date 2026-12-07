<#
.SYNOPSIS
  Backs up the portal database to C:\AbadareRecon\backups, checks the backup can be read, and (optionally) puts a
  zipped copy in an off-server folder such as a OneDrive-synced folder. Deletes old backups on both sides.
  Used by the nightly scheduled task and before every deployment.

.PARAMETER CopyTo
  Folder that receives a .zip copy of each nightly backup, e.g. a OneDrive folder that syncs to Abadare's OneDrive /
  SharePoint. Leave empty for a local-only backup. Pre-deploy backups are not copied (they stay local).

.EXAMPLE
  .\backup-database.ps1 -DatabaseName AbadareRecon -CopyTo 'C:\Users\Administrator\OneDrive - Abadare\Portal backups'
#>
param(
    [string] $DatabaseName = 'AbadareRecon',
    [string] $Instance = 'localhost\SQLEXPRESS',
    [int] $KeepDays = 14,
    [string] $Label = 'nightly',
    [string] $CopyTo = '',
    [int] $CopyKeepDays = 30
)
$ErrorActionPreference = 'Stop'
$folder = 'C:\AbadareRecon\backups'
$log = Join-Path $folder 'backup-log.txt'
function Log([string] $m) { $line = "{0:yyyy-MM-dd HH:mm:ss}  {1}  {2}" -f (Get-Date), $DatabaseName, $m; Add-Content -Path $log -Value $line; Write-Host $line }

try {
    Import-Module SqlServer
    New-Item -ItemType Directory -Force -Path $folder | Out-Null
    $stamp = Get-Date -Format 'yyyyMMdd_HHmm'
    $name = "{0}_{1}_{2}" -f $DatabaseName, $stamp, $Label
    $file = Join-Path $folder "$name.bak"

    # Full backup with page checksums, then prove the file is readable.
    Invoke-Sqlcmd -ServerInstance $Instance -TrustServerCertificate -QueryTimeout 1800 -Query `
        "BACKUP DATABASE [$DatabaseName] TO DISK = N'$file' WITH INIT, CHECKSUM, NAME = N'$DatabaseName $Label';"
    Invoke-Sqlcmd -ServerInstance $Instance -TrustServerCertificate -QueryTimeout 1800 -Query `
        "RESTORE VERIFYONLY FROM DISK = N'$file' WITH CHECKSUM;"
    $mb = [math]::Round((Get-Item $file).Length / 1MB, 1)
    Log "backup OK: $file ($mb MB, verified)"

    # Off-server copy (zipped: .bak files compress to roughly a fifth). Written as .tmp and renamed, so OneDrive
    # never uploads a half-written file.
    if ($CopyTo -and $Label -eq 'nightly') {
        New-Item -ItemType Directory -Force -Path $CopyTo | Out-Null
        $zipTmp = Join-Path $folder "$name.zip"
        if (Test-Path $zipTmp) { Remove-Item $zipTmp -Force }
        Compress-Archive -Path $file -DestinationPath $zipTmp -CompressionLevel Optimal
        $dest = Join-Path $CopyTo "$name.zip"
        Copy-Item $zipTmp "$dest.tmp" -Force
        Move-Item "$dest.tmp" $dest -Force
        Remove-Item $zipTmp -Force
        $zmb = [math]::Round((Get-Item $dest).Length / 1MB, 1)
        Log "copy OK: $dest ($zmb MB)"
        Get-ChildItem $CopyTo -Filter "$DatabaseName*.zip" | Where-Object LastWriteTime -lt (Get-Date).AddDays(-$CopyKeepDays) | Remove-Item -Force
    }

    # Local retention: nightly backups for -KeepDays; pre-deploy backups for 60 days.
    Get-ChildItem $folder -Filter "$DatabaseName*_nightly.bak" | Where-Object LastWriteTime -lt (Get-Date).AddDays(-$KeepDays) | Remove-Item -Force
    Get-ChildItem $folder -Filter "$DatabaseName*_predeploy.bak" | Where-Object LastWriteTime -lt (Get-Date).AddDays(-60) | Remove-Item -Force
    Write-Host "Backup written: $file"
}
catch {
    Log "FAILED: $($_.Exception.Message)"
    # Leave a marker the admin sees at a glance, and fail the scheduled task (Last Run Result <> 0).
    Set-Content -Path (Join-Path $folder "LAST-BACKUP-FAILED-$DatabaseName.txt") -Value ("{0:yyyy-MM-dd HH:mm}  {1}" -f (Get-Date), $_.Exception.Message)
    exit 1
}
Remove-Item (Join-Path $folder "LAST-BACKUP-FAILED-$DatabaseName.txt") -ErrorAction SilentlyContinue
