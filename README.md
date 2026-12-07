# Abadare Recon Portal

Receipts, cheques, petty cash, supplier payments and bank reconciliation for Abadare Chemicals. The accountant uploads
the Co-op statements and BC open ledger entries, allocates each statement line (the portal suggests the customer /
vendor and invoices), and exports BC journals. No approval workflow; the Internal Auditor has read-only access.

Forked from the Demka Reconciliation Portal (Zelo). Product developed by Zelo AI · © 2026 Zelo Technologies.
Current release: see `Directory.Build.props` and `CHANGELOG.md`.

## Layout
| Path | What |
|---|---|
| `src/Abadare.Recon.Core` | Bank CSV readers, BC ledger import (xlsx/csv), receipt matcher, journal builder, xlsx writer, PIN hashing |
| `src/Abadare.Recon.Web` | ASP.NET Core 10 API + single-page app (`wwwroot`), EF Core (SQL Server; SQLite for dev) |
| `tests/Abadare.Recon.Tests` | Co-op reader, ledger import, matching and journal tests |
| `deploy/` | `build-release.ps1` (PC) and `server/` scripts (Windows VPS: IIS + SQL Server Express) |
| `docs/` | `VERSIONING.md`, `GO-LIVE.md` |

## Run it on this PC (quick)
```powershell
cd C:\dev\Abadare-Recon-Portal
powershell -ExecutionPolicy Bypass -File .\run-local.ps1          # asks for the bootstrap phone and PIN the first time
powershell -ExecutionPolicy Bypass -File .\run-local.ps1 -Reset   # fresh local database
```
Starts the portal at http://localhost:5181 in its own window, checks it, signs in once with the bootstrap admin and
writes `local-check.txt`.

## First time on the development PC
```powershell
cd C:\dev\Abadare-Recon-Portal
dotnet tool restore
dotnet ef migrations add InitialCreate -p src/Abadare.Recon.Web -o Data/Migrations   # once, before the first SQL Server deploy
dotnet test
cd src\Abadare.Recon.Web
dotnet user-secrets set "Bootstrap:AdminPhone" "07XXXXXXXX"
dotnet user-secrets set "Bootstrap:AdminPin" "482916"
dotnet run      # http://localhost:5181 – SQLite (abadare-dev.db)
```
Sign in as **System Admin** with the bootstrap phone and PIN, choose your own PIN, then under Administration add the
bank accounts (with their BC bank account no.), the users (issue PINs), the settings (journal templates, petty cash
account, count difference account) and the expense categories' G/L accounts.

## Daily routine (accountant)
1. **Uploads:** the bank CSV for each account; the BC Customer (and Vendor) Ledger Entries, open only, when invoices change.
2. **Day statements:** Start the day → check each suggestion (Accept / Allocate…) → allocate charges, transfers and petty
   cash movements → Finalise → download the journals and import them in BC (Edit in Excel on the journal page, or paste
   into a configuration package).
3. **Cheques:** record each cheque when received; bank post-dated ones on their date (bell); mark cleared / bounced.
4. **Petty cash:** vouchers, cash received, top-ups, banking; count the cash; export the General / Cash Receipt Journal.
5. **Bank reconciliation:** check nothing is left unallocated or unexported for the period.

## Release and deploy
See `docs/VERSIONING.md` and `docs/GO-LIVE.md`. In short: bump `VersionPrefix`, add a migration if the model changed,
commit, run `.\deploy\build-release.ps1`, copy both zips to the server, run `deploy-release.ps1` for test, check, then live.
