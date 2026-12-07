# Changelog — Abadare Recon Portal

Product developed by Zelo AI · © 2026 Zelo Technologies. Versions follow `docs/VERSIONING.md`.

## 0.9.1 — 7 Dec 2026 (first server deployment)
- **Fix:** the InitialCreate migration had been generated for SQLite (the dev database) and failed on SQL Server
  ("Database setup failed" on the first deploy). A design-time factory now makes `dotnet ef` always generate
  SQL Server migrations; the migration was regenerated. `build-check.ps1` refuses a SQLite migration.
- Server scripts: `01-install-prerequisites.ps1` finds dotnet on a new server; `04-check-portal.ps1` (portal and
  bootstrap check); `run-local.ps1` (run and check on the dev PC); local databases and check reports are git-ignored.

## 0.9.0 — 7 Dec 2026 (first test build, not deployed)
Forked from the Demka Reconciliation Portal 1.9.x (scrum 7 Dec 2026: separate repo, own version line). Demka-only code
removed: OfBiz route statements, Fresh Milk Sales, supervisor/CFO review and master-change approvals, trip analysis,
coordinator and route accounts. Kept: Co-op/KCB/I&M/Equity statement readers, phone + PIN sign-in, xlsx writer,
versioning, audit log, IIS / SQL Server deploy kit.

New for Abadare:
- **Roles:** Accountant (does all the work, no approval step), Internal Auditor (read-only + audit log), System Admin.
- **Uploads:** bank statement CSVs per account (KES collections, KES and USD current accounts); BC Customer and Vendor
  Ledger Entries (Open in Excel, .xlsx or .csv) replace the open entries; customer / vendor lists.
- **Day statements:** one per bank account and day. Every line gets a suggestion — customer no. or invoice no. (or
  External Document No.) in the paybill reference/narration, a payer seen before (phone, reference, name — learned from the
  accountant's choices), the payer's name, or a banked cheque of the same amount; oldest invoices first, rest on account.
  Lines are allocated to a customer, vendor, G/L account, petty cash (top-up / banking) or excluded with a reason; partial
  allocations; finalise / reopen with reason.
- **BC journals** (Edit-in-Excel layout, one line per applied invoice): Cash Receipt Journal (customer, applied),
  Payment Journal (vendor, applied; USD with the day's exchange rate for Amount (LCY)), General Journal (G/L, petty cash).
  Exports are stamped so nothing is exported twice; re-download; cancel releases the items.
- **Cheques register:** received (incl. post-dated) → banked → cleared / bounced, returned, cancelled; reminders under
  the bell from N days before the cheque date; banked cheques suggested when the deposit appears on the statement.
- **Petty cash:** book with running balance; cash received from customers (applied to invoices), payment vouchers
  (expense category → G/L, or a vendor with its invoices), top-ups, cash banked, receipt photo/PDF, void, cash count
  with denominations and the difference posted; exports to General / Cash Receipt Journal; low-balance reminder.
- **Bank reconciliation report** per account and period: allocated by kind, not allocated, not exported, by day,
  cheques held and deposits in transit.
- **Branding:** Abadare Chemicals logo on the sign-in page and menu, emblem as the browser icon, Abadare navy/green colours.
- **Server:** `deploy/server/00-verify-server.ps1` read-only server check (Contabo VPS); dotnet-ef tool 10.0.15.
- **Settings:** company name, journal templates, default batch, petty cash account (G/L or bank), float, count
  difference account, dimensions, post-dated cheque reminder days.
