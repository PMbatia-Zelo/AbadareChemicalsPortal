<#
.SYNOPSIS
  READ-ONLY health check of the Abadare Recon Portal server (Contabo Windows VPS). Changes nothing.
  Checks the same set-up as the Demka server: Windows, IIS, .NET 10 Hosting Bundle, SQL Server Express, the SqlServer
  module, C:\AbadareRecon folders, IIS pools and sites, databases and logins, settings files, firewall, DNS, HTTPS,
  backups, and the sites' /api/health. Contabo specifics: public IP, RDP exposure, SQL port, time zone, disk, updates.

  Run in PowerShell as Administrator on the VM (RDP):
    powershell -ExecutionPolicy Bypass -File .\00-verify-server.ps1 -HostName recon.<domain> -TestHostName test-recon.<domain>
  Writes C:\AbadareRecon\server-check.txt (created if missing). Copy that file to the PC folder
  C:\dev\Abadare-Recon-Portal so Claude can read it. On a brand-new VM most items show TODO: that is expected.
#>
param(
    [string] $HostName = '',
    [string] $TestHostName = '',
    [string] $Instance = 'localhost\SQLEXPRESS',
    [string] $Root = 'C:\AbadareRecon'
)
$ErrorActionPreference = 'Continue'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
New-Item -ItemType Directory -Force -Path $Root | Out-Null
$report = Join-Path $Root 'server-check.txt'
$results = New-Object System.Collections.Generic.List[object]
$section = ''

function Sec($name) { $script:section = $name; Write-Host "`n== $name" -ForegroundColor Cyan }
function Add-Check($status, $item, $detail = '') {
    # (Not named R: 'r' is a built-in alias for Invoke-History and aliases win over functions.)
    # PASS = as required; WARN = works but should be looked at; TODO = set-up step not done yet; FAIL = wrong / broken; INFO = facts
    $script:results.Add([pscustomobject]@{ Section = $script:section; Status = $status; Item = $item; Detail = "$detail" })
    $c = @{ PASS = 'Green'; WARN = 'Yellow'; TODO = 'Magenta'; FAIL = 'Red'; INFO = 'Gray' }[$status]
    Write-Host ("  [{0}] {1}{2}" -f $status, $item, $(if ($detail) { " - $detail" } else { '' })) -ForegroundColor $c
}
function Try-Run([scriptblock] $b) { try { & $b } catch { $null } }

# ---------------------------------------------------------------- 1. Windows
Sec '1. Windows server'
Add-Check $(if ($isAdmin) { 'PASS' } else { 'WARN' }) 'Running as Administrator' $(if (-not $isAdmin) { 'some checks need admin; re-run as Administrator' })
$os = Get-CimInstance Win32_OperatingSystem
Add-Check 'INFO' 'OS' "$($os.Caption) build $($os.BuildNumber), $([math]::Round($os.TotalVisibleMemorySize/1MB,1)) GB RAM, $((Get-CimInstance Win32_Processor | Measure-Object NumberOfLogicalProcessors -Sum).Sum) logical CPUs"
Add-Check $(if ($os.Caption -match 'Server') { 'PASS' } else { 'WARN' }) 'Windows Server edition' $os.Caption
Add-Check 'INFO' 'Computer name' $env:COMPUTERNAME
$tz = (Get-TimeZone)
Add-Check $(if ($tz.Id -eq 'E. Africa Standard Time') { 'PASS' } else { 'WARN' }) 'Time zone (Nairobi, for the 01:30 backup and reminders)' "$($tz.Id) $($tz.BaseUtcOffset)"
$up = (Get-Date) - $os.LastBootUpTime
Add-Check 'INFO' 'Uptime' ("{0:N1} days" -f $up.TotalDays)
foreach ($d in Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3') {
    $freeGb = [math]::Round($d.FreeSpace/1GB,1); $sizeGb = [math]::Round($d.Size/1GB,1)
    Add-Check $(if ($freeGb -ge 20) { 'PASS' } else { 'WARN' }) "Disk $($d.DeviceID) free" "$freeGb of $sizeGb GB"
}
$ips = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -notmatch '^(127\.|169\.254\.)' }
Add-Check 'INFO' 'Server IPv4 addresses' (($ips | ForEach-Object { "$($_.IPAddress) ($($_.InterfaceAlias))" }) -join '; ')
$pub = Try-Run { (Invoke-RestMethod -Uri 'https://api.ipify.org' -TimeoutSec 10) }
Add-Check $(if ($pub) { 'INFO' } else { 'WARN' }) 'Public IP / outbound HTTPS' $(if ($pub) { $pub } else { 'no outbound HTTPS (needed for the Hosting Bundle download, Let''s Encrypt, Windows Update)' })
$lastHotfix = Try-Run { Get-HotFix | Where-Object InstalledOn | Sort-Object InstalledOn -Descending | Select-Object -First 1 }
if ($lastHotfix) {
    $age = ((Get-Date) - $lastHotfix.InstalledOn).Days
    Add-Check $(if ($age -le 45) { 'PASS' } else { 'WARN' }) 'Latest Windows update' "$($lastHotfix.HotFixID) installed $($lastHotfix.InstalledOn.ToString('dd MMM yyyy')) ($age days ago)"
} else { Add-Check 'WARN' 'Latest Windows update' 'none found - run Windows Update' }
$pendingReboot = (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') -or (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired')
Add-Check $(if ($pendingReboot) { 'WARN' } else { 'PASS' }) 'No reboot pending' $(if ($pendingReboot) { 'restart the server before installing' })
$def = Try-Run { Get-MpComputerStatus }
if ($def) { Add-Check $(if ($def.RealTimeProtectionEnabled) { 'PASS' } else { 'WARN' }) 'Microsoft Defender real-time protection' "signatures $($def.AntivirusSignatureLastUpdated)" } else { Add-Check 'WARN' 'Microsoft Defender' 'status not available' }

# ---------------------------------------------------------------- 2. Remote access and firewall
Sec '2. Remote access and firewall'
$fw = Get-NetFirewallProfile -ErrorAction SilentlyContinue
foreach ($p in $fw) { Add-Check $(if ($p.Enabled) { 'PASS' } else { 'FAIL' }) "Windows Firewall on ($($p.Name))" }
$rdpPort = Try-Run { (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp').PortNumber }
$nla = Try-Run { (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp').UserAuthentication }
Add-Check 'INFO' 'RDP port' $rdpPort
Add-Check $(if ($nla -eq 1) { 'PASS' } else { 'FAIL' }) 'RDP requires Network Level Authentication'
$rdpRules = Get-NetFirewallRule -Enabled True -Direction Inbound -Action Allow -ErrorAction SilentlyContinue | Where-Object { $_.DisplayGroup -eq 'Remote Desktop' -or $_.DisplayName -match 'Remote Desktop|RDP' }
$rdpOpen = $false
foreach ($r in $rdpRules) {
    $addr = ($r | Get-NetFirewallAddressFilter).RemoteAddress
    if ($addr -contains 'Any') { $rdpOpen = $true }
}
Add-Check $(if ($rdpOpen) { 'WARN' } else { 'PASS' }) 'RDP limited to known IP addresses' $(if ($rdpOpen) { 'RDP is open to the whole internet: restrict the Remote Desktop rules to Zelo/Abadare IPs (or use the Contabo firewall)' } else { 'scoped' })
$admin = Try-Run { Get-LocalUser -Name 'Administrator' }
if ($admin) { Add-Check 'INFO' 'Built-in Administrator account' "enabled=$($admin.Enabled), password last set $($admin.PasswordLastSet)" }
$lockout = (net accounts) -join ' '
Add-Check $(if ($lockout -match 'Lockout threshold:\s+(\d+)' -and [int]$Matches[1] -gt 0) { 'PASS' } else { 'WARN' }) 'Account lockout after failed sign-ins' $(if ($lockout -match 'Lockout threshold:\s+(\S+)') { "threshold $($Matches[1])" })
foreach ($port in 80, 443) {
    $rule = Get-NetFirewallRule -DisplayName "Abadare Recon HTTP $port" -ErrorAction SilentlyContinue
    Add-Check $(if ($rule -and $rule.Enabled -eq 'True') { 'PASS' } else { 'TODO' }) "Firewall allows port $port (02-create-site.ps1)"
}
$sqlOpen = Get-NetFirewallRule -Enabled True -Direction Inbound -Action Allow -ErrorAction SilentlyContinue | Where-Object {
    ($_ | Get-NetFirewallPortFilter).LocalPort -contains '1433' }
Add-Check $(if ($sqlOpen) { 'FAIL' } else { 'PASS' }) 'SQL Server port 1433 closed to the internet' $(if ($sqlOpen) { ($sqlOpen.DisplayName -join ', ') })
$listen = Try-Run { Get-NetTCPConnection -State Listen | Where-Object { $_.LocalAddress -in '0.0.0.0', '::' } | Select-Object -ExpandProperty LocalPort -Unique | Sort-Object }
Add-Check 'INFO' 'Ports listening on all addresses' ($listen -join ', ')

# ---------------------------------------------------------------- 3. Prerequisites (01-install-prerequisites.ps1)
Sec '3. Prerequisites (01-install-prerequisites.ps1)'
$iis = Try-Run { Get-WindowsFeature Web-Server }
Add-Check $(if ($iis.Installed) { 'PASS' } else { 'TODO' }) 'IIS installed'
foreach ($f in 'Web-Static-Content', 'Web-Default-Doc', 'Web-Http-Logging', 'Web-Filtering', 'Web-Stat-Compression', 'Web-Dyn-Compression', 'Web-Mgmt-Console') {
    $x = Try-Run { Get-WindowsFeature $f }
    if ($iis.Installed) { Add-Check $(if ($x.Installed) { 'PASS' } else { 'TODO' }) "IIS feature $f" }
}
$webdav = Try-Run { Get-WindowsFeature Web-DAV-Publishing }
if ($webdav.Installed) { Add-Check 'WARN' 'WebDAV is installed' 'not needed; it blocks PUT/DELETE API calls unless removed from the site' }
$ancm = Test-Path "$env:windir\System32\inetsrv\aspnetcorev2.dll"
Add-Check $(if ($ancm) { 'PASS' } else { 'TODO' }) 'ASP.NET Core IIS module (Hosting Bundle)'
$runtimes = Try-Run { & dotnet --list-runtimes 2>$null }
$asp10 = $runtimes | Where-Object { $_ -match '^Microsoft\.AspNetCore\.App 10\.' }
Add-Check $(if ($asp10) { 'PASS' } else { 'TODO' }) '.NET 10 ASP.NET Core runtime' (($asp10 | ForEach-Object { ($_ -split ' ')[1] }) -join ', ')
$sqlSvc = Get-Service -Name 'MSSQL$SQLEXPRESS' -ErrorAction SilentlyContinue
Add-Check $(if ($sqlSvc -and $sqlSvc.Status -eq 'Running') { 'PASS' } elseif ($sqlSvc) { 'FAIL' } else { 'TODO' }) 'SQL Server Express (SQLEXPRESS) service running' $(if ($sqlSvc) { "$($sqlSvc.Status), start $($sqlSvc.StartType)" } else { 'not installed: install SQL Server 2025 Express (Basic)' })
if ($sqlSvc) { Add-Check $(if ($sqlSvc.StartType -eq 'Automatic') { 'PASS' } else { 'WARN' }) 'SQL Server starts automatically' }
$sqlMod = Get-Module -ListAvailable -Name SqlServer | Sort-Object Version -Descending | Select-Object -First 1
Add-Check $(if ($sqlMod) { 'PASS' } else { 'TODO' }) 'SqlServer PowerShell module' $(if ($sqlMod) { $sqlMod.Version })
foreach ($d in 'site', 'site-test', 'releases', 'incoming', 'keys', 'keys-test', 'logs', 'backups') {
    Add-Check $(if (Test-Path "$Root\$d") { 'PASS' } else { 'TODO' }) "Folder $Root\$d"
}
$kit = @('01-install-prerequisites.ps1', '02-create-site.ps1', '03-schedule-backup.ps1', 'backup-database.ps1', 'deploy-release.ps1', 'write-settings.ps1', 'grant-app-access.sql', 'prepare-database-dba.sql')
$missing = $kit | Where-Object { -not (Test-Path (Join-Path $PSScriptRoot $_)) }
Add-Check $(if (-not $missing) { 'PASS' } else { 'TODO' }) "Server kit in $PSScriptRoot" $(if ($missing) { 'missing: ' + ($missing -join ', ') })

# ---------------------------------------------------------------- 4. IIS sites (02-create-site.ps1, write-settings.ps1)
Sec '4. IIS sites and settings'
$haveIisModule = [bool](Try-Run { Import-Module WebAdministration -ErrorAction Stop; $true })
foreach ($e in @(@{ Env = 'live'; Pool = 'ReconPortal'; Path = "$Root\site"; Keys = "$Root\keys"; Db = 'AbadareRecon'; Host = $HostName },
                 @{ Env = 'test'; Pool = 'ReconPortalTest'; Path = "$Root\site-test"; Keys = "$Root\keys-test"; Db = 'AbadareReconTest'; Host = $TestHostName })) {
    $n = $e.Env
    if (-not $haveIisModule) { Add-Check 'TODO' "[$n] IIS site" 'IIS not installed yet'; continue }
    $pool = Try-Run { Get-Item "IIS:\AppPools\$($e.Pool)" -ErrorAction Stop }
    if (-not $pool) { Add-Check 'TODO' "[$n] App pool $($e.Pool)"; continue }
    Add-Check 'PASS' "[$n] App pool $($e.Pool)" "state $($pool.State)"
    Add-Check $(if ($pool.managedRuntimeVersion -eq '') { 'PASS' } else { 'FAIL' }) "[$n] Pool runs No Managed Code"
    Add-Check $(if ($pool.startMode -eq 'AlwaysRunning') { 'PASS' } else { 'WARN' }) "[$n] Pool AlwaysRunning"
    Add-Check $(if ($pool.processModel.idleTimeout -eq [TimeSpan]::Zero) { 'PASS' } else { 'WARN' }) "[$n] Pool idle timeout off"
    Add-Check $(if ($pool.processModel.loadUserProfile) { 'PASS' } else { 'FAIL' }) "[$n] Pool loads user profile (needed for cookie keys)"
    $site = Try-Run { Get-Website -Name $e.Pool }
    if (-not $site) { Add-Check 'TODO' "[$n] Website $($e.Pool)"; continue }
    Add-Check $(if ($site.State -eq 'Started') { 'PASS' } else { 'FAIL' }) "[$n] Website $($e.Pool)" "state $($site.State), folder $($site.physicalPath)"
    $binds = (Get-WebBinding -Name $e.Pool | ForEach-Object { "$($_.protocol) $($_.bindingInformation)" }) -join '; '
    Add-Check 'INFO' "[$n] Bindings" $binds
    if ($e.Host) {
        Add-Check $(if ($binds -match [regex]::Escape(":80:$($e.Host)")) { 'PASS' } else { 'FAIL' }) "[$n] HTTP binding for $($e.Host)"
        Add-Check $(if ($binds -match [regex]::Escape(":443:$($e.Host)")) { 'PASS' } else { 'TODO' }) "[$n] HTTPS binding for $($e.Host) (win-acme)"
    }
    $settings = Join-Path $e.Path 'appsettings.Production.json'
    if (Test-Path $settings) {
        $j = Try-Run { Get-Content $settings -Raw | ConvertFrom-Json }
        Add-Check 'PASS' "[$n] appsettings.Production.json"
        Add-Check $(if ($j.ConnectionStrings.Recon -match "Database=$($e.Db);") { 'PASS' } else { 'FAIL' }) "[$n] Connection string uses $($e.Db)" ($j.ConnectionStrings.Recon -replace 'Password=[^;]*', 'Password=***')
        Add-Check $(if ($j.DataProtection.KeysPath -eq $e.Keys) { 'PASS' } else { 'FAIL' }) "[$n] Cookie keys folder" $j.DataProtection.KeysPath
        if ($e.Host) { Add-Check $(if ($j.AllowedHosts -eq $e.Host) { 'PASS' } else { 'WARN' }) "[$n] AllowedHosts" $j.AllowedHosts }
        $boot = $j.Bootstrap -and $j.Bootstrap.AdminPin
        Add-Check $(if ($boot) { 'WARN' } else { 'PASS' }) "[$n] Bootstrap admin PIN removed after first sign-in" $(if ($boot) { 'still in the file: remove the Bootstrap section once the System Admin has signed in' })
        $acl = (icacls $settings) -join ' '
        Add-Check $(if ($acl -match 'Users:|Everyone:') { 'FAIL' } else { 'PASS' }) "[$n] Settings file readable by admins and the pool only"
    } else { Add-Check 'TODO' "[$n] appsettings.Production.json (write-settings.ps1)" }
    $rel = Join-Path $e.Path 'release.json'
    if (Test-Path $rel) { $rj = Get-Content $rel -Raw | ConvertFrom-Json; Add-Check 'INFO' "[$n] Deployed release" "$($rj.release), $($rj.deployedAt) by $($rj.deployedBy)" }
    else { Add-Check 'TODO' "[$n] First release deployed (deploy-release.ps1)" }
    Add-Check $(if (Test-Path $e.Keys) { 'PASS' } else { 'TODO' }) "[$n] Keys folder $($e.Keys)"
}

# ---------------------------------------------------------------- 5. SQL Server databases
Sec '5. SQL Server databases and logins'
if ($sqlSvc -and $sqlSvc.Status -eq 'Running' -and $sqlMod) {
    Import-Module SqlServer -ErrorAction SilentlyContinue
    $q = { param($sql) Invoke-Sqlcmd -ServerInstance $Instance -TrustServerCertificate -Query $sql -ErrorAction Stop }
    $ver = Try-Run { & $q "SELECT SERVERPROPERTY('ProductVersion') v, SERVERPROPERTY('Edition') e, SERVERPROPERTY('ProductLevel') l, IS_SRVROLEMEMBER('sysadmin') sa" }
    if ($ver) {
        Add-Check 'INFO' 'SQL Server' "$($ver.e) $($ver.v) $($ver.l)"
        Add-Check $(if ($ver.sa -eq 1) { 'PASS' } else { 'WARN' }) 'You are a SQL administrator (sysadmin)' $(if ($ver.sa -ne 1) { 'deployments need sysadmin, or prepare-database-dba.sql run once by one' })
        $tcp = Try-Run { & $q "SELECT COUNT(*) n FROM sys.dm_exec_connections WHERE net_transport = 'TCP' AND local_tcp_port IS NOT NULL" }
        foreach ($db in 'AbadareRecon', 'AbadareReconTest') {
            $d = Try-Run { & $q "SELECT name, recovery_model_desc r, state_desc s FROM sys.databases WHERE name = N'$db'" }
            if (-not $d) { Add-Check 'TODO' "Database $db (prepare-database-dba.sql or first deploy)"; continue }
            Add-Check $(if ($d.s -eq 'ONLINE') { 'PASS' } else { 'FAIL' }) "Database $db" "$($d.s), recovery $($d.r)"
            $mig = Try-Run { & $q "IF OBJECT_ID(N'[$db].dbo.__EFMigrationsHistory') IS NOT NULL SELECT TOP 1 MigrationId m, (SELECT COUNT(*) FROM [$db].dbo.__EFMigrationsHistory) n FROM [$db].dbo.__EFMigrationsHistory ORDER BY MigrationId DESC" }
            Add-Check $(if ($mig) { 'PASS' } else { 'TODO' }) "$db tables created (migrations)" $(if ($mig) { "$($mig.n) applied, latest $($mig.m)" })
            $pool = if ($db -eq 'AbadareRecon') { 'ReconPortal' } else { 'ReconPortalTest' }
            $u = Try-Run { & $q "USE [$db]; SELECT r.name role FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id = m.role_principal_id JOIN sys.database_principals p ON p.principal_id = m.member_principal_id WHERE p.name = N'IIS APPPOOL\$pool'" }
            $roles = ($u | ForEach-Object { $_.role }) -join ', '
            Add-Check $(if ($roles -match 'db_datareader' -and $roles -match 'db_datawriter' -and $roles -notmatch 'db_owner') { 'PASS' } elseif ($roles) { 'WARN' } else { 'TODO' }) "IIS APPPOOL\$pool on $db read/write only" $roles
        }
        $bk = Try-Run { & $q "SELECT d.name, MAX(b.backup_finish_date) last FROM sys.databases d LEFT JOIN msdb.dbo.backupset b ON b.database_name = d.name WHERE d.name IN (N'AbadareRecon', N'AbadareReconTest') GROUP BY d.name" }
        foreach ($b in $bk) {
            $last = $b.last
            if ($last -is [DBNull] -or -not $last) { Add-Check 'TODO' "Last backup of $($b.name)" 'never' }
            else { $h = ((Get-Date) - [datetime]$last).TotalHours; Add-Check $(if ($h -le 26) { 'PASS' } else { 'WARN' }) "Last backup of $($b.name)" ("{0:dd MMM yyyy HH:mm} ({1:N0} h ago)" -f [datetime]$last, $h) }
        }
    } else { Add-Check 'FAIL' 'Connect to SQL Server' "could not run a query on $Instance as $env:USERNAME" }
} else { Add-Check 'TODO' 'SQL checks' 'SQL Server Express or the SqlServer module is not installed yet' }

# ---------------------------------------------------------------- 6. Backups (03-schedule-backup.ps1)
Sec '6. Backups'
foreach ($db in 'AbadareRecon') {
    $t = Get-ScheduledTask -TaskName "Abadare Recon backup ($db)" -ErrorAction SilentlyContinue
    if ($t) {
        $i = Get-ScheduledTaskInfo -TaskName $t.TaskName
        Add-Check $(if ($t.State -ne 'Disabled') { 'PASS' } else { 'FAIL' }) "Nightly backup task ($db)" "next $($i.NextRunTime), last $($i.LastRunTime), result $($i.LastTaskResult)"
        Add-Check $(if ($i.LastTaskResult -eq 0) { 'PASS' } else { 'WARN' }) "Last backup task run succeeded"
        $arg = ($t.Actions | Select-Object -First 1).Arguments
        Add-Check $(if ($arg -match '-CopyTo') { 'PASS' } else { 'WARN' }) 'Backups copied off the server' $(if ($arg -match '-CopyTo\s+"([^"]+)"') { $Matches[1] } else { 'no -CopyTo folder: a lost VPS would lose the backups too' })
    } else { Add-Check 'TODO' "Nightly backup task ($db)" '03-schedule-backup.ps1' }
}
$baks = Get-ChildItem "$Root\backups" -Filter *.bak -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending
Add-Check $(if ($baks) { 'INFO' } else { 'TODO' }) 'Backup files on the server' $(if ($baks) { "$($baks.Count) files, latest $($baks[0].Name) $($baks[0].LastWriteTime)" })

# ---------------------------------------------------------------- 7. DNS, HTTPS and the sites
Sec '7. DNS, HTTPS and site health'
foreach ($h in @($HostName, $TestHostName) | Where-Object { $_ }) {
    $a = Try-Run { Resolve-DnsName $h -Type A -DnsOnly -ErrorAction Stop | Where-Object Type -eq 'A' }
    $addr = ($a | ForEach-Object { $_.IPAddress }) -join ', '
    Add-Check $(if (-not $a) { 'TODO' } elseif ($pub -and ($a.IPAddress -contains $pub)) { 'PASS' } else { 'WARN' }) "DNS A record $h" $(if ($a) { "$addr$(if ($pub -and -not ($a.IPAddress -contains $pub)) { " (server public IP is $pub)" })" } else { 'not found' })
    $cert = Get-ChildItem Cert:\LocalMachine\WebHosting, Cert:\LocalMachine\My -ErrorAction SilentlyContinue | Where-Object { $_.DnsNameList.Unicode -contains $h } | Sort-Object NotAfter -Descending | Select-Object -First 1
    if ($cert) { $days = ($cert.NotAfter - (Get-Date)).Days; Add-Check $(if ($days -ge 20) { 'PASS' } else { 'WARN' }) "TLS certificate for $h" "issuer $($cert.Issuer -replace '^.*?CN=([^,]+).*$','$1'), expires $($cert.NotAfter.ToString('dd MMM yyyy')) ($days days)" }
    else { Add-Check 'TODO' "TLS certificate for $h" 'win-acme (Let''s Encrypt) not run yet' }
    foreach ($scheme in 'http', 'https') {
        $r = Try-Run { Invoke-WebRequest -Uri "${scheme}://$h/api/health" -UseBasicParsing -TimeoutSec 15 -MaximumRedirection 0 -ErrorAction Stop }
        if ($r -and $r.StatusCode -eq 200) { Add-Check 'PASS' "${scheme}://$h/api/health" $r.Content }
        else {
            $err = $Error[0].Exception.Message
            Add-Check $(if ($scheme -eq 'https' -and -not $cert) { 'TODO' } else { 'WARN' }) "${scheme}://$h/api/health" $err
        }
    }
}
if (-not $HostName) { Add-Check 'INFO' 'Host names' 'not given: re-run with -HostName recon.<domain> -TestHostName test-recon.<domain> to check DNS, HTTPS and the sites' }
$wacs = Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -match 'win-acme' }
Add-Check $(if ($wacs) { 'PASS' } else { 'TODO' }) 'Certificate auto-renewal task (win-acme)' $(if ($wacs) { ($wacs.TaskName -join ', ') })
foreach ($h in @($HostName, $TestHostName) | Where-Object { $_ }) {
    $local = Try-Run { Invoke-WebRequest -Uri 'http://localhost/api/health' -Headers @{ Host = $h } -UseBasicParsing -TimeoutSec 15 -ErrorAction Stop }
    Add-Check $(if ($local -and $local.StatusCode -eq 200) { 'PASS' } else { 'TODO' }) "Site answers on the server itself ($h)" $(if ($local) { $local.Content })
}

# ---------------------------------------------------------------- summary
$sum = $results | Group-Object Status | ForEach-Object { "$($_.Name) $($_.Count)" }
$lines = @("Abadare Recon Portal - server check", "Server $env:COMPUTERNAME, run $(Get-Date -Format 'yyyy-MM-dd HH:mm') by $env:USERDOMAIN\$env:USERNAME (admin: $isAdmin)",
    "Host names: live '$HostName', test '$TestHostName'", "Summary: $($sum -join ', ')", '')
foreach ($g in $results | Group-Object Section) {
    $lines += "== $($g.Name)"
    foreach ($r in $g.Group) { $lines += ("[{0}] {1}{2}" -f $r.Status, $r.Item, $(if ($r.Detail) { " - $($r.Detail)" } else { '' })) }
    $lines += ''
}
$lines | Set-Content -Path $report -Encoding UTF8
Write-Host "`nSummary: $($sum -join ', ')" -ForegroundColor Cyan
Write-Host "Report written to $report. Copy it to C:\dev\Abadare-Recon-Portal on the PC for Claude." -ForegroundColor Cyan
