<#
.SYNOPSIS
  Start the Abadare Recon Portal on this PC (http://localhost:5181, SQLite database) with the first System Admin
  ready to sign in, then check that it is running.

  Run from C:\dev\Abadare-Recon-Portal:
    powershell -ExecutionPolicy Bypass -File .\run-local.ps1                 # asks for the phone and PIN the first time
    powershell -ExecutionPolicy Bypass -File .\run-local.ps1 -Reset          # start again with an empty local database
    powershell -ExecutionPolicy Bypass -File .\run-local.ps1 -CheckOnly      # portal already running: only check it

  What it does:
    1. Checks the .NET 10 SDK.
    2. Stores the bootstrap phone and PIN as user secrets (Bootstrap:AdminPhone / Bootstrap:AdminPin) on this PC only;
       they never go into the repo. The portal gives them to the System Admin the first time it starts with a database
       where the admin has no PIN yet (so on an existing local database they are ignored: use -Reset to start fresh).
    3. Starts the portal in its own window (dotnet run) and waits until /api/health answers.
    4. Checks /api/version, the sign-in page and the logo, then signs in with the bootstrap phone and PIN and shows
       whether the PIN change is pending.
    5. Writes local-check.txt next to this script (no PIN in it). Close the portal window to stop the portal.
#>
param(
    [string] $AdminPhone,
    [string] $AdminPin,
    [switch] $Reset,
    [switch] $CheckOnly,
    [int] $Port = 5181
)
$ErrorActionPreference = 'Continue'
Set-Location $PSScriptRoot
$web = Join-Path $PSScriptRoot 'src\Abadare.Recon.Web'
$base = "http://localhost:$Port"
$log = New-Object System.Collections.Generic.List[string]
$counts = @{ PASS = 0; WARN = 0; FAIL = 0; INFO = 0 }
function Say($status, $item, $detail = '') {
    $counts[$status]++
    $line = "[{0}] {1}{2}" -f $status, $item, $(if ($detail) { " - $detail" } else { '' })
    $script:log.Add($line)
    Write-Host "  $line" -ForegroundColor (@{ PASS = 'Green'; WARN = 'Yellow'; FAIL = 'Red'; INFO = 'Gray' }[$status])
}
function Get-Url([string] $path, $session) {
    try {
        $p = @{ Uri = "$base$path"; UseBasicParsing = $true; TimeoutSec = 10; ErrorAction = 'Stop' }
        if ($session) { $p.WebSession = $session }
        $r = Invoke-WebRequest @p
        return @{ Code = [int]$r.StatusCode; Body = $r.Content }
    } catch {
        $code = 0
        if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode }
        return @{ Code = $code; Body = $_.Exception.Message }
    }
}
function Mask($p) { if ($p -and $p.Length -ge 6) { $p.Substring(0, 4) + '***' + $p.Substring($p.Length - 3) } else { "$p" } }

$log.Add('Abadare Recon Portal - local run check')
$log.Add("PC $env:COMPUTERNAME, $(Get-Date -Format 'yyyy-MM-dd HH:mm'), $base")
Write-Host "`n== Abadare Recon Portal on this PC ($base)" -ForegroundColor Cyan

# 1. .NET SDK
$sdks = & dotnet --list-sdks 2>$null
$sdk10 = $sdks | Where-Object { $_ -match '^10\.' }
if ($sdk10) { Say 'PASS' '.NET 10 SDK' (($sdk10 | ForEach-Object { ($_ -split ' ')[0] }) -join ', ') }
else { Say 'FAIL' '.NET 10 SDK' 'not found: install the .NET 10 SDK'; $log | Set-Content (Join-Path $PSScriptRoot 'local-check.txt') -Encoding UTF8; return }

$running = (Get-Url '/api/health').Code -eq 200
if ($running) { Say 'INFO' 'Portal' "already running on port $Port" }

if (-not $CheckOnly) {
    if ($running) {
        Say 'WARN' 'Not started again' "a portal is already running on port $Port. Close its window first, or use -CheckOnly"
    } else {
        # 2. Local database and bootstrap secrets
        if ($Reset) {
            Get-ChildItem $web -Filter 'abadare-dev.db*' -ErrorAction SilentlyContinue | Remove-Item -Force
            Say 'INFO' 'Local database' 'deleted (-Reset): the portal creates a new empty one'
        }
        $secrets = & dotnet user-secrets list --project $web 2>$null
        $havePhone = $secrets | Where-Object { $_ -match '^Bootstrap:AdminPhone' }
        $havePin = $secrets | Where-Object { $_ -match '^Bootstrap:AdminPin' }
        if (-not $AdminPhone -and -not $havePhone) { $AdminPhone = Read-Host 'Bootstrap admin phone (07XXXXXXXX)' }
        if (-not $AdminPin -and -not $havePin) {
            $sec = Read-Host 'Bootstrap admin PIN (4-6 digits, not 1234 / 1111)' -AsSecureString
            $AdminPin = [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
        }
        if ($AdminPhone) { & dotnet user-secrets set 'Bootstrap:AdminPhone' $AdminPhone --project $web | Out-Null }
        if ($AdminPin) { & dotnet user-secrets set 'Bootstrap:AdminPin' $AdminPin --project $web | Out-Null }
        $secrets = & dotnet user-secrets list --project $web 2>$null
        $phoneLine = $secrets | Where-Object { $_ -match '^Bootstrap:AdminPhone = (.+)$' } | Select-Object -First 1
        $savedPhone = if ($phoneLine -match '^Bootstrap:AdminPhone = (.+)$') { $Matches[1].Trim() } else { $null }
        Say $(if ($savedPhone -and ($secrets -match '^Bootstrap:AdminPin')) { 'PASS' } else { 'FAIL' }) 'Bootstrap user secrets' "phone $(Mask $savedPhone), PIN $(if ($secrets -match '^Bootstrap:AdminPin') { 'stored' } else { 'missing' })"
        $dbExists = [bool](Get-ChildItem $web -Filter 'abadare-dev.db' -ErrorAction SilentlyContinue)
        if ($dbExists) { Say 'INFO' 'Local database' 'exists: bootstrap applies only if the admin has no PIN yet (use -Reset for a fresh start)' }

        # 3. Start the portal in its own window
        Write-Host '  Starting the portal (first start builds the code, give it a minute)...' -ForegroundColor Cyan
        $proc = Start-Process -FilePath 'powershell' -WorkingDirectory $web -PassThru `
            -ArgumentList '-NoExit', '-Command', "`$host.UI.RawUI.WindowTitle = 'Abadare Recon Portal - close this window to stop'; dotnet run --launch-profile Abadare.Recon.Web"
        $deadline = (Get-Date).AddSeconds(180)
        do {
            Start-Sleep -Seconds 3
            $running = (Get-Url '/api/health').Code -eq 200
        } until ($running -or (Get-Date) -gt $deadline -or $proc.HasExited)
        if (-not $running) {
            Say 'FAIL' 'Portal did not start' 'look at the portal window for the error (build error, port in use, database)'
            $log | Set-Content (Join-Path $PSScriptRoot 'local-check.txt') -Encoding UTF8
            return
        }
        Say 'PASS' 'Portal started' "process $($proc.Id)"
    }
}

if (-not $running) {
    Say 'FAIL' 'Portal not running' "nothing answers at $base. Run without -CheckOnly to start it"
    $log | Set-Content (Join-Path $PSScriptRoot 'local-check.txt') -Encoding UTF8
    return
}

# 4. Checks
$h = Get-Url '/api/health'
Say $(if ($h.Code -eq 200) { 'PASS' } else { 'FAIL' }) '/api/health' $h.Body
$v = Get-Url '/api/version'
$label = $null; try { $label = ($v.Body | ConvertFrom-Json).label } catch { }
Say $(if ($v.Code -eq 200) { 'PASS' } else { 'FAIL' }) '/api/version' $(if ($label) { $label } else { $v.Body })
$page = Get-Url '/'
Say $(if ($page.Code -eq 200 -and $page.Body -match 'Abadare Recon Portal') { 'PASS' } else { 'FAIL' }) 'Sign-in page' "HTTP $($page.Code)"
foreach ($f in 'logo.png', 'logo-full.png', 'favicon.png', 'app.js', 'app.css') {
    $r = Get-Url "/$f"
    Say $(if ($r.Code -eq 200) { 'PASS' } else { 'FAIL' }) "/$f" "HTTP $($r.Code)"
}
$me = Get-Url '/api/me'
Say $(if ($me.Code -eq 401) { 'PASS' } else { 'WARN' }) 'Signed-out request refused (401)' "HTTP $($me.Code)"

# Sign in with the bootstrap phone and PIN (read from the user secrets; the PIN is never printed)
$secrets = & dotnet user-secrets list --project $web 2>$null
$sp = $null; $spin = $null
foreach ($l in $secrets) {
    if ($l -match '^Bootstrap:AdminPhone = (.+)$') { $sp = $Matches[1].Trim() }
    if ($l -match '^Bootstrap:AdminPin = (.+)$') { $spin = $Matches[1].Trim() }
}
if ($sp -and $spin) {
    try {
        $body = @{ phone = $sp; pin = $spin } | ConvertTo-Json -Compress
        $r = Invoke-WebRequest -Uri "$base/api/auth/login" -Method Post -ContentType 'application/json' -Body $body -SessionVariable s -UseBasicParsing -TimeoutSec 10 -ErrorAction Stop
        $who = $r.Content | ConvertFrom-Json
        Say 'PASS' 'Bootstrap sign-in' "signed in as $($who.name) ($($who.role)); PIN change required: $($who.mustChangePin)"
        if ($who.mustChangePin) { Say 'INFO' 'Next' "open $base, sign in with phone $(Mask $sp) and the bootstrap PIN, and choose your own PIN" }
        try { Invoke-WebRequest -Uri "$base/api/auth/logout" -Method Post -WebSession $s -UseBasicParsing -TimeoutSec 10 | Out-Null } catch { }
    } catch {
        $msg = $_.ErrorDetails.Message
        try { $msg = ($msg | ConvertFrom-Json).error } catch { }
        if (-not $msg) { $msg = $_.Exception.Message }
        Say 'WARN' 'Bootstrap sign-in' "$msg. If you already changed the PIN in the portal, sign in with your own PIN (expected). If you never signed in, run again with -Reset."
    }
} else { Say 'WARN' 'Bootstrap sign-in' 'no bootstrap phone/PIN stored in the user secrets' }

$summary = ($counts.GetEnumerator() | Where-Object Value | Sort-Object Name | ForEach-Object { "$($_.Name) $($_.Value)" }) -join ', '
$log.Insert(2, "Summary: $summary")
$log | Set-Content (Join-Path $PSScriptRoot 'local-check.txt') -Encoding UTF8
Write-Host "`nSummary: $summary. Open $base in your browser. Report: local-check.txt" -ForegroundColor Cyan
