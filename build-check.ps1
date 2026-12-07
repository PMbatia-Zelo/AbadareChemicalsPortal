<#
  First build of the Abadare Recon Portal on the development PC.
  Run from C:\dev\Abadare-Recon-Portal:   powershell -ExecutionPolicy Bypass -File .\build-check.ps1
  It restores the EF tool, builds, runs the tests, creates the InitialCreate migration (once, when the build is clean),
  and writes everything to build-log.txt so Claude can read the result and fix any errors.
#>
$ErrorActionPreference = 'Continue'
Set-Location $PSScriptRoot
$log = Join-Path $PSScriptRoot 'build-log.txt'
"Abadare Recon Portal build check $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')" | Out-File $log -Encoding utf8
function Step($title, [scriptblock] $cmd) {
    Write-Host "== $title" -ForegroundColor Cyan
    "`n== $title" | Out-File $log -Append -Encoding utf8
    $out = & $cmd 2>&1 | Out-String
    $code = $LASTEXITCODE
    $out | Out-File $log -Append -Encoding utf8
    "exit code: $code" | Out-File $log -Append -Encoding utf8
    Write-Host ($(if ($code -eq 0) { "   ok" } else { "   FAILED (exit $code)" })) -ForegroundColor ($(if ($code -eq 0) { 'Green' } else { 'Red' }))
    return $code
}
Step 'dotnet --info (SDKs)' { dotnet --list-sdks } | Out-Null
Step 'tool restore' { dotnet tool restore } | Out-Null
$b = Step 'build' { dotnet build Abadare.Recon.slnx --nologo -v q -clp:NoSummary }
if ($b -eq 0) {
    Step 'test' { dotnet test Abadare.Recon.slnx --nologo --no-build -v q } | Out-Null
    if (-not (Test-Path 'src\Abadare.Recon.Web\Data\Migrations')) {
        Step 'migration InitialCreate' { dotnet ef migrations add InitialCreate -p src/Abadare.Recon.Web -o Data/Migrations } | Out-Null
        Step 'build after migration' { dotnet build Abadare.Recon.slnx --nologo -v q -clp:NoSummary } | Out-Null
    }
    # The server runs SQL Server: a migration generated for SQLite (the dev database) breaks the deployment.
    $sqlite = Select-String -Path 'src\Abadare.Recon.Web\Data\Migrations\*.cs' -Pattern 'Sqlite:Autoincrement' -List -ErrorAction SilentlyContinue
    if ($sqlite) {
        "`n== migration check`nFAILED: migrations generated for SQLite: $($sqlite.Filename -join ', '). Delete src\Abadare.Recon.Web\Data\Migrations and run this script again." | Out-File $log -Append -Encoding utf8
        Write-Host "== migration check`n   FAILED: SQLite migration found. Delete src\Abadare.Recon.Web\Data\Migrations and run again." -ForegroundColor Red
    } elseif (Test-Path 'src\Abadare.Recon.Web\Data\Migrations') {
        "`n== migration check`nok: SQL Server migrations" | Out-File $log -Append -Encoding utf8
        Write-Host '== migration check' -ForegroundColor Cyan; Write-Host '   ok (SQL Server)' -ForegroundColor Green
    }
}
Write-Host "Done. Results in $log" -ForegroundColor Cyan
