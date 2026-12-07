<#
.SYNOPSIS
  Is the portal running on this server, and can the first System Admin sign in? READ-ONLY (changes nothing).

  For each site (test and/or live) it checks, from the server itself (works before DNS and HTTPS are ready):
    1. IIS app pool and website state
    2. http://<host>/api/health answered by this server (version, commit)
    3. https://<host> answered by this server, and whether the certificate is valid
    4. The sign-in page is served
    5. Bootstrap: the Bootstrap section in appsettings.Production.json, the System Admin row in the database
       (phone set? PIN set? PIN change pending? locked?), and what to do next
    6. Optional sign-in test with the phone and PIN you type (-TestSignIn). A wrong PIN counts towards the lock-out.
    7. Recent errors from the Windows Application log (ASP.NET Core module / .NET)

  Run in PowerShell as Administrator on the server:
    cd C:\AbadareRecon\deploy\server
    powershell -ExecutionPolicy Bypass -File .\04-check-portal.ps1                     # test and live
    powershell -ExecutionPolicy Bypass -File .\04-check-portal.ps1 -Environment test -TestSignIn
  Writes C:\AbadareRecon\portal-check.txt (no PINs or full phone numbers in it). Copy it to the PC folder
  C:\dev\Abadare-Recon-Portal for Claude.
#>
param(
    [ValidateSet('test', 'live', 'both')] [string] $Environment = 'both',
    [string] $LiveHostName = 'recon.abadarechemicals.co.ke',
    [string] $TestHostName = 'test-recon.abadarechemicals.co.ke',
    [string] $Instance = 'localhost\SQLEXPRESS',
    [switch] $TestSignIn
)
$ErrorActionPreference = 'Continue'
$out = New-Object System.Collections.Generic.List[string]
$counts = @{ PASS = 0; WARN = 0; FAIL = 0; TODO = 0; INFO = 0 }
function Say($status, $item, $detail = '') {
    $counts[$status]++
    $line = "[{0}] {1}{2}" -f $status, $item, $(if ($detail) { " - $detail" } else { '' })
    $script:out.Add($line)
    $c = @{ PASS = 'Green'; WARN = 'Yellow'; TODO = 'Magenta'; FAIL = 'Red'; INFO = 'Gray' }[$status]
    Write-Host "  $line" -ForegroundColor $c
}
function Head($t) { $script:out.Add(''); $script:out.Add("== $t"); Write-Host "`n== $t" -ForegroundColor Cyan }
function Mask($phone) { if ($phone -and $phone.Length -ge 6) { $phone.Substring(0, 6) + '***' + $phone.Substring($phone.Length - 3) } else { "$phone" } }

# curl.exe pinned to 127.0.0.1 for the host name, so DNS is not needed. Returns @{ Code; Body; Error }.
function LocalCall([string] $url, [string] $hostName, [int] $port, [string] $method = 'GET', [string] $jsonBody = '', [string] $jar = '', [switch] $Insecure) {
    $ca = @('-s', '--max-time', '30', '--resolve', "${hostName}:${port}:127.0.0.1", '-o', '-', '-w', "`n__CODE__%{http_code}", '-X', $method)
    if ($Insecure) { $ca += '-k' }
    if ($jar) { $ca += @('-c', $jar, '-b', $jar) }
    $tmp = $null
    if ($jsonBody) {
        $tmp = [IO.Path]::GetTempFileName()
        [IO.File]::WriteAllText($tmp, $jsonBody, (New-Object Text.UTF8Encoding $false))
        $ca += @('-H', 'Content-Type: application/json', '--data-binary', "@$tmp")
    }
    $ca += $url
    $raw = (& curl.exe @ca 2>&1 | Out-String)
    $exit = $LASTEXITCODE
    if ($tmp) { Remove-Item $tmp -Force -ErrorAction SilentlyContinue }
    $i = $raw.LastIndexOf('__CODE__')
    if ($i -lt 0) { return @{ Code = 0; Body = ''; Error = "curl exit $exit $($raw.Trim())" } }
    return @{ Code = [int]($raw.Substring($i + 8).Trim()); Body = $raw.Substring(0, $i).Trim(); Error = $(if ($exit -ne 0) { "curl exit $exit" } else { '' }) }
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$out.Add('Abadare Recon Portal - portal and bootstrap check')
$out.Add("Server $env:COMPUTERNAME, run $(Get-Date -Format 'yyyy-MM-dd HH:mm') by $env:USERNAME (admin: $isAdmin)")
if (-not $isAdmin) { Write-Warning 'Run as Administrator: the database and IIS checks need it.' }
$haveIis = [bool](Get-Module -ListAvailable WebAdministration)
if ($haveIis) { Import-Module WebAdministration -ErrorAction SilentlyContinue }
$haveSql = [bool](Get-Module -ListAvailable SqlServer)
if ($haveSql) { Import-Module SqlServer -ErrorAction SilentlyContinue }

$sites = @()
if ($Environment -in 'test', 'both') { $sites += @{ Env = 'test'; Pool = 'ReconPortalTest'; Path = 'C:\AbadareRecon\site-test'; Db = 'AbadareReconTest'; Host = $TestHostName } }
if ($Environment -in 'live', 'both') { $sites += @{ Env = 'live'; Pool = 'ReconPortal'; Path = 'C:\AbadareRecon\site'; Db = 'AbadareRecon'; Host = $LiveHostName } }

foreach ($s in $sites) {
    $h = $s.Host
    Head "$($s.Env.ToUpper()) - $h"

    # 1. IIS
    if (-not $haveIis) { Say 'TODO' 'IIS' 'not installed (01-install-prerequisites.ps1)'; continue }
    $pool = Get-Item "IIS:\AppPools\$($s.Pool)" -ErrorAction SilentlyContinue
    $site = Get-Website -Name $s.Pool -ErrorAction SilentlyContinue
    if (-not $pool -or -not $site) { Say 'TODO' "IIS site $($s.Pool)" '02-create-site.ps1 not run for this environment'; continue }
    Say $(if ($pool.State -eq 'Started') { 'PASS' } else { 'FAIL' }) "App pool $($s.Pool)" $pool.State
    Say $(if ($site.State -eq 'Started') { 'PASS' } else { 'FAIL' }) "Website $($s.Pool)" $site.State
    if (Test-Path (Join-Path $s.Path 'app_offline.htm')) { Say 'FAIL' 'Site is offline' 'app_offline.htm is still in the site folder: a deployment did not finish' }
    $dll = Test-Path (Join-Path $s.Path 'Abadare.Recon.Web.dll')
    Say $(if ($dll) { 'PASS' } else { 'TODO' }) 'Portal files deployed' $(if (-not $dll) { 'deploy-release.ps1 not run yet' })
    $relFile = Join-Path $s.Path 'release.json'
    if (Test-Path $relFile) { $rel = Get-Content $relFile -Raw | ConvertFrom-Json; Say 'INFO' 'Release' "$($rel.release), deployed $($rel.deployedAt) by $($rel.deployedBy)" }

    # 2. HTTP health on this server
    $r = LocalCall "http://$h/api/health" $h 80
    if ($r.Code -eq 200) { Say 'PASS' "http://$h/api/health (this server)" $r.Body }
    elseif ($r.Code -eq 503) { Say 'FAIL' "http://$h/api/health (this server)" "503: the portal runs but cannot reach its database. $($r.Body)" }
    elseif ($r.Code -eq 500 -or $r.Code -eq 502) { Say 'FAIL' "http://$h/api/health (this server)" "$($r.Code): the portal did not start - see the errors section below" }
    elseif ($r.Code -eq 404) { Say 'FAIL' "http://$h/api/health (this server)" "404: IIS has no site bound to $h on port 80" }
    else { Say 'FAIL' "http://$h/api/health (this server)" "HTTP $($r.Code) $($r.Error) $($r.Body)" }

    # 3. HTTPS on this server
    $https = LocalCall "https://$h/api/version" $h 443
    $httpsOk = $false
    if ($https.Code -eq 200) {
        $httpsOk = $true
        $v = $null; try { $v = $https.Body | ConvertFrom-Json } catch { }
        Say 'PASS' "https://$h (this server, valid certificate)" $(if ($v) { $v.label } else { $https.Body })
    } else {
        $k = LocalCall "https://$h/api/version" $h 443 -Insecure
        if ($k.Code -eq 200) { Say 'WARN' "https://$h answers but the certificate is not valid for it" 'run win-acme for this site' }
        else { Say 'TODO' "https://$h" 'no HTTPS binding yet (win-acme)' }
    }

    # 4. Sign-in page
    if ($httpsOk) {
        $page = LocalCall "https://$h/" $h 443
        Say $(if ($page.Code -eq 200 -and $page.Body -match 'Abadare Recon Portal') { 'PASS' } else { 'FAIL' }) 'Sign-in page served' "HTTP $($page.Code)"
        $logo = LocalCall "https://$h/logo-full.png" $h 443
        Say $(if ($logo.Code -eq 200) { 'PASS' } else { 'WARN' }) 'Abadare logo served' "HTTP $($logo.Code)"
    } else {
        Say 'INFO' 'Sign-in page' 'the portal sends browsers to HTTPS, so the sign-in page works only after win-acme'
    }

    # 5. Bootstrap
    $settingsFile = Join-Path $s.Path 'appsettings.Production.json'
    $bootPhone = $null; $bootPinSet = $false; $bootPinProblem = $null
    if (Test-Path $settingsFile) {
        $j = Get-Content $settingsFile -Raw | ConvertFrom-Json
        if ($j.Bootstrap) {
            $bootPhone = "$($j.Bootstrap.AdminPhone)" -replace '\s', ''
            $pin = "$($j.Bootstrap.AdminPin)"
            $bootPinSet = $pin -ne ''
            if ($pin -notmatch '^\d{4,6}$') { $bootPinProblem = 'must be 4 to 6 digits' }
            elseif ($pin -match '^(\d)\1+$') { $bootPinProblem = 'all digits the same' }
            else {
                $up = $true; $down = $true
                for ($i = 1; $i -lt $pin.Length; $i++) { $d = [int][char]$pin[$i] - [int][char]$pin[$i - 1]; if ($d -ne 1) { $up = $false }; if ($d -ne -1) { $down = $false } }
                if ($up -or $down) { $bootPinProblem = 'a sequence like 1234 or 4321' }
            }
            Say 'INFO' 'Bootstrap section in appsettings.Production.json' "phone $(Mask $bootPhone), PIN $(if ($bootPinSet) { 'set' } else { 'missing' })"
            if ($bootPinProblem) { Say 'FAIL' 'Bootstrap PIN' "${bootPinProblem}: the portal will refuse it. Re-run write-settings.ps1 with another PIN, then restart the pool" }
        } else { Say 'INFO' 'Bootstrap section' 'none (normal after the first sign-in)' }
    } else { Say 'TODO' 'appsettings.Production.json' 'write-settings.ps1 not run for this environment' }

    if ($haveSql) {
        try {
            $q = "SELECT TOP 1 Id, FullName, Phone, CASE WHEN PinHash IS NULL THEN 0 ELSE 1 END HasPin, CAST(MustChangePin AS int) MustChangePin, CAST(IsActive AS int) IsActive, FailedPinAttempts, LockedUntil FROM dbo.Users WHERE Role = 'SystemAdmin' ORDER BY Id"
            $a = Invoke-Sqlcmd -ServerInstance $Instance -Database $s.Db -TrustServerCertificate -Query $q -ErrorAction Stop
            $n = Invoke-Sqlcmd -ServerInstance $Instance -Database $s.Db -TrustServerCertificate -Query "SELECT Role, COUNT(*) n FROM dbo.Users GROUP BY Role" -ErrorAction Stop
            Say 'INFO' 'Users in the database' (($n | ForEach-Object { "$($_.Role) $($_.n)" }) -join ', ')
            if (-not $a) { Say 'FAIL' 'System Admin row' 'missing: run deploy-release.ps1 again (it loads the starting data)' }
            else {
                $phone = if ($a.Phone -is [DBNull]) { $null } else { "$($a.Phone)" }
                $locked = -not ($a.LockedUntil -is [DBNull]) -and ([DateTimeOffset]$a.LockedUntil) -gt [DateTimeOffset]::UtcNow
                Say 'INFO' 'System Admin' "$($a.FullName): phone $(if ($phone) { Mask $phone } else { 'not set' }), PIN $(if ($a.HasPin -eq 1) { 'set' } else { 'not set' }), must change PIN $([bool]$a.MustChangePin), active $([bool]$a.IsActive), failed attempts $($a.FailedPinAttempts)"
                if ($locked) { Say 'FAIL' 'System Admin is locked out' "until $($a.LockedUntil) (UTC). Wait, or clear it: UPDATE dbo.Users SET LockedUntil = NULL, FailedPinAttempts = 0 WHERE Id = $($a.Id)" }
                if ($a.HasPin -eq 0) {
                    if ($bootPinSet -and -not $bootPinProblem) {
                        Say 'FAIL' 'Bootstrap not applied yet' "the settings have a phone and PIN but the admin has no PIN. Restart the pool (Restart-WebAppPool $($s.Pool)), open the site once, and run this check again; if it stays, see the errors below"
                    } else { Say 'TODO' 'Bootstrap' 'no PIN yet: run write-settings.ps1 with -AdminPhone and -AdminPin, then restart the pool' }
                } elseif ($a.MustChangePin) {
                    Say 'PASS' 'Bootstrap applied' "sign in at https://$h with phone $(Mask $phone) and the bootstrap PIN; the portal then asks for a new PIN"
                    if ($bootPhone -and $phone -and ($phone -replace '^\+254', '0') -ne ($bootPhone -replace '^\+254', '0' -replace '^254', '0')) {
                        Say 'WARN' 'Bootstrap phone differs from the admin phone in the database' 'sign in with the database phone shown above'
                    }
                } else {
                    Say 'PASS' 'System Admin has signed in and chosen a PIN'
                    if ($bootPinSet) { Say 'WARN' 'Remove the Bootstrap section' "delete it from $settingsFile (it is not used any more and holds a PIN)" }
                }
            }
        } catch {
            $m = $_.Exception.Message
            if ($m -match 'Cannot open database|does not exist') { Say 'TODO' "Database $($s.Db)" 'not created yet: run deploy-release.ps1' }
            elseif ($m -match 'Invalid object name') { Say 'TODO' "Database $($s.Db)" 'exists but has no tables: run deploy-release.ps1' }
            else { Say 'FAIL' "Database $($s.Db)" $m }
        }
    } else { Say 'TODO' 'Database checks' 'SqlServer PowerShell module not installed (01-install-prerequisites.ps1)' }

    # 6. Optional sign-in test
    if ($TestSignIn) {
        if (-not $httpsOk) { Say 'INFO' 'Sign-in test' 'skipped: needs HTTPS (the sign-in cookie is HTTPS-only)' }
        else {
            Write-Host "  Sign-in test for $h (a wrong PIN counts towards the lock-out)" -ForegroundColor Cyan
            $tp = Read-Host '  Phone'
            $tpin = Read-Host '  PIN' -AsSecureString
            $plain = [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($tpin))
            $jar = [IO.Path]::GetTempFileName()
            $body = @{ phone = $tp; pin = $plain } | ConvertTo-Json -Compress
            $plain = $null
            $login = LocalCall "https://$h/api/auth/login" $h 443 'POST' $body $jar
            $body = $null
            if ($login.Code -eq 200) {
                $me = $null; try { $me = $login.Body | ConvertFrom-Json } catch { }
                Say 'PASS' 'Sign-in test' "signed in as $($me.name) ($($me.role)); PIN change required: $($me.mustChangePin)"
                LocalCall "https://$h/api/auth/logout" $h 443 'POST' '{}' $jar | Out-Null
            } else {
                $msg = $null; try { $msg = ($login.Body | ConvertFrom-Json).error } catch { }
                Say 'FAIL' 'Sign-in test' "HTTP $($login.Code): $(if ($msg) { $msg } else { $login.Body })"
            }
            Remove-Item $jar -Force -ErrorAction SilentlyContinue
        }
    }
}

# 7. Recent errors (last 24 hours)
Head 'Recent errors in the Windows Application log (24 h)'
$ev = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2, 3; StartTime = (Get-Date).AddHours(-24) } -ErrorAction SilentlyContinue |
    Where-Object { $_.ProviderName -match 'AspNetCore|\.NET Runtime|ASP\.NET|Abadare' } | Select-Object -First 8
if (-not $ev) { Say 'PASS' 'No portal errors or warnings in the last 24 hours' }
foreach ($e in $ev) {
    $msg = ($e.Message -split "`r?`n" | Where-Object { $_.Trim() } | Select-Object -First 4) -join ' | '
    if ($msg.Length -gt 600) { $msg = $msg.Substring(0, 600) + '...' }
    Say $(if ($e.Level -le 2) { 'FAIL' } else { 'WARN' }) "$($e.TimeCreated.ToString('dd MMM HH:mm')) $($e.ProviderName)" $msg
}

$summary = ($counts.GetEnumerator() | Where-Object Value | Sort-Object Name | ForEach-Object { "$($_.Name) $($_.Value)" }) -join ', '
$out.Insert(2, "Summary: $summary")
$file = 'C:\AbadareRecon\portal-check.txt'
New-Item -ItemType Directory -Force -Path (Split-Path $file) | Out-Null
$out | Set-Content -Path $file -Encoding UTF8
Write-Host "`nSummary: $summary" -ForegroundColor Cyan
Write-Host "Report written to $file. Copy it to C:\dev\Abadare-Recon-Portal on the PC for Claude." -ForegroundColor Cyan
