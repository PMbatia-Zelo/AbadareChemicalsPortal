<#
.SYNOPSIS
  Deploys a release package built by build-release.ps1 to the live or test site.
.DESCRIPTION
  1. Unpacks the zip into C:\AbadareRecon\releases\<name>
  2. Backs up the database (if it exists)
  3. Takes the site offline (app_offline.htm), copies the new files, keeps appsettings.Production.json
  4. Creates or updates the database and loads starting data (dotnet ... --setup-database, as you)
  5. Gives the IIS pool read/write access to the database
  6. Brings the site back and checks /api/health
  Run in PowerShell as Administrator. Your account must be a SQL Server administrator, or owner of the portal database
  after a SQL admin has run prepare-database-dba.sql once (needed for Azure Run Command, which runs as SYSTEM).
.EXAMPLE
  .\deploy-release.ps1 -ZipPath C:\AbadareRecon\incoming\AbadareRecon-20261123-0700-v1.0.0-ab12cd3.zip -HostName recon.abadarechemicals.co.ke
.EXAMPLE
  # Roll back to an earlier release already on the server
  .\deploy-release.ps1 -ReleaseFolder C:\AbadareRecon\releases\AbadareRecon-20261122-1500-v1.0.0-9f8e7d6 -HostName recon.abadarechemicals.co.ke
#>
#Requires -RunAsAdministrator
param(
    [string] $ZipPath,
    [string] $ReleaseFolder,
    [Parameter(Mandatory)] [string] $HostName,
    [ValidateSet('live', 'test')] [string] $Environment = 'live',
    [string] $Instance = 'localhost\SQLEXPRESS',
    [int] $KeepReleases = 5
)
$ErrorActionPreference = 'Stop'
Import-Module SqlServer
$pool = if ($Environment -eq 'live') { 'ReconPortal' } else { 'ReconPortalTest' }
$site = if ($Environment -eq 'live') { 'C:\AbadareRecon\site' } else { 'C:\AbadareRecon\site-test' }
$settings = Join-Path $site 'appsettings.Production.json'

if (-not (Test-Path $settings)) {
    throw "Missing $settings. Copy appsettings.Production.template.json there and fill it in first."
}
$conn = (Get-Content $settings -Raw | ConvertFrom-Json).ConnectionStrings.Recon
if ($conn -notmatch 'Database=([^;]+)') { throw 'Could not read the database name from the connection string.' }
$database = $Matches[1]

# 1. Unpack
if ($ZipPath) {
    if (-not (Test-Path $ZipPath)) { throw "Release package not found: $ZipPath" }
    $name = [IO.Path]::GetFileNameWithoutExtension($ZipPath)
    $ReleaseFolder = "C:\AbadareRecon\releases\$name"
    if (Test-Path $ReleaseFolder) { Remove-Item -Recurse -Force $ReleaseFolder }
    Expand-Archive -Path $ZipPath -DestinationPath $ReleaseFolder
} elseif (-not $ReleaseFolder -or -not (Test-Path $ReleaseFolder)) {
    throw 'Give -ZipPath (new release) or -ReleaseFolder (existing release to roll back to).'
}
Write-Host "Deploying $(Split-Path -Leaf $ReleaseFolder) to $Environment ($HostName)" -ForegroundColor Cyan

# 2. Back up first, if the database exists
# SQL Server's own service account writes the .bak files.
icacls 'C:\AbadareRecon\backups' /grant ('NT Service\MSSQL$' + $Instance.Split('\')[-1] + ':(OI)(CI)M') /Q | Out-Null
$exists = Invoke-Sqlcmd -ServerInstance $Instance -TrustServerCertificate -Query "SELECT DB_ID(N'$database') AS Id"
if ($exists.Id -isnot [DBNull]) {
    & (Join-Path $PSScriptRoot 'backup-database.ps1') -DatabaseName $database -Instance $Instance -Label 'predeploy'
}

# 3. Offline, copy, keep server-only files
Set-Content -Path (Join-Path $site 'app_offline.htm') -Value '<!doctype html><title>Updating</title><p style="font-family:sans-serif;padding:2em">The Abadare Recon Portal is being updated. Please try again in a minute.</p>'
Start-Sleep -Seconds 3
robocopy $ReleaseFolder $site /MIR /XF appsettings.Production.json app_offline.htm /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "Copying files failed (robocopy exit code $LASTEXITCODE). The site is still offline; fix and re-run." }

# Record what was deployed where. The portal shows it in its footer and at /api/version (release.json is replaced on
# every deployment, so it always describes the files now in the site).
$info = [ordered]@{
    release     = (Split-Path -Leaf $ReleaseFolder)
    environment = $Environment
    deployedAt  = (Get-Date).ToString('o')
    deployedBy  = $env:USERNAME
}
[IO.File]::WriteAllText((Join-Path $site 'release.json'), ($info | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))
$releaseTxt = Join-Path $site 'release.txt'
if (Test-Path $releaseTxt) { Get-Content $releaseTxt | ForEach-Object { Write-Host "  $_" } }

# 4. Database: create or update, starting master data (only into empty tables), bootstrap admin
Push-Location $site
try {
    $env:ASPNETCORE_ENVIRONMENT = 'Production'
    dotnet .\Abadare.Recon.Web.dll --setup-database
    if ($LASTEXITCODE -ne 0) { throw 'Database setup failed. The site is still offline. Restore the pre-deploy backup or fix and re-run.' }
} finally { Pop-Location }

# 5. App pool access to the database
Invoke-Sqlcmd -ServerInstance $Instance -TrustServerCertificate -InputFile (Join-Path $PSScriptRoot 'grant-app-access.sql') `
    -Variable "PoolName=$pool", "DatabaseName=$database"

# 6. Back online and check
Remove-Item -Force (Join-Path $site 'app_offline.htm')
Restart-WebAppPool -Name $pool
Start-Sleep -Seconds 5
# Check the site on this server itself (works before DNS and the certificate exist): ask IIS for the host name on 127.0.0.1.
$health = curl.exe -s --max-time 60 --resolve "${HostName}:80:127.0.0.1" "http://$HostName/api/health"
if ($LASTEXITCODE -ne 0 -or $health -notmatch '"status":"ok"') {
    Write-Warning "Health check failed on this server: $health"
} else {
    Write-Host "Health check on this server: $health" -ForegroundColor Green
    try {
        $public = Invoke-RestMethod -Uri "https://$HostName/api/version" -TimeoutSec 20
        Write-Host "Public HTTPS check: $($public.label)" -ForegroundColor Green
    } catch {
        Write-Warning "Not reachable at https://$HostName yet ($($_.Exception.Message)). Normal until DNS points here and win-acme has issued the certificate."
    }
}


# Keep the last few releases for roll-back
Get-ChildItem 'C:\AbadareRecon\releases' -Directory | Sort-Object CreationTime -Descending | Select-Object -Skip $KeepReleases | Remove-Item -Recurse -Force
Write-Host 'Deployment complete.' -ForegroundColor Green
