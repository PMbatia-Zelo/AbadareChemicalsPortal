# Go-live checklist — Abadare Recon Portal (Contabo Windows VPS)

Decided 7 Dec 2026: Contabo **Windows** VPS, reusing the deploy kit (IIS + SQL Server Express + PowerShell), own DNS.

## A. Before the first deploy (Zelo)
1. `dotnet ef migrations add InitialCreate -p src/Abadare.Recon.Web -o Data/Migrations` on the dev PC; commit.
2. Bump `VersionPrefix` when ready (0.9.x test builds; 1.0.0 for live), commit, push, `deploy\build-release.ps1`.

## B. Server (once)
1. Contabo Windows VPS (2 vCPU / 8 GB is enough). Windows Update, strong Administrator password, RDP restricted to Zelo IPs.
2. Copy the server kit to `C:\AbadareRecon\deploy`; run `01-install-prerequisites.ps1` (IIS, ASP.NET Core 10 hosting bundle, SQL Server Express).
3. Run `prepare-database-dba.sql` (creates AbadareRecon and AbadareReconTest).
4. DNS: A records `recon.<abadare domain>` and `test-recon.<abadare domain>` → the VPS IP.
5. `02-create-site.ps1 -HostName recon.<domain>` and `-HostName test-recon.<domain> -Environment test`.
6. `write-settings.ps1` per environment (connection string, host name, bootstrap admin phone + PIN).
7. HTTPS with win-acme (Let's Encrypt) for both host names; firewall: 80/443 open, 1433 closed.
8. `03-schedule-backup.ps1 -CopyTo '<off-server folder: Abadare OneDrive or object storage>'`; test a restore.

## C. Each release
`deploy-release.ps1 -ZipPath C:\AbadareRecon\incoming\AbadareRecon-…zip -HostName test-recon.<domain> -Environment test`,
check the footer version and `/api/health`, then the same for live.

## D. Set-up in the portal (System Admin, with the accountant)
- Bank accounts: Co-op collections (KES, RECEIPTS, paybill), Co-op KES current (PAYMENTS), Co-op USD current
  (USD, PAYMENTS) — each with its **BC bank account no.**
- Settings: journal template names (CASHRCPT / PAYMENT / GENERAL or Abadare's), default batch, **petty cash account**
  (G/L or bank) and float, **count difference G/L account**.
- Expense categories: replace every **TBC** with the G/L account.
- Users: accountant (batch name), George (Internal Auditor), Marian (System Admin); issue PINs.
- First uploads: Customer and Vendor Ledger Entries (open), a week of statements.

## E. Test before live (with Abadare's accountant)
1. Import one Cash Receipt Journal file with an applied line into a BC **test company**; check it applies to the invoice.
2. Same for a Payment Journal line in USD (Currency Code, Amount (LCY)) and a General Journal petty cash voucher.
3. Confirm Document No. / External Document No. rules and the batch names exist in BC.
