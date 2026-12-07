using System.Security.Claims;
using Abadare.Recon.Core.Export;
using Abadare.Recon.Core.Journals;
using Abadare.Recon.Web.Auth;
using Abadare.Recon.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Abadare.Recon.Web.Services;

public sealed record ExportBody(string? Source, int? DayId, DateOnly? To, string? Journal);

/// <summary>
/// BC journal exports. Creating an export stamps the items (allocations / petty cash entries) with the export id so they
/// are never exported twice; the file can be downloaded again from the export; cancelling an export (e.g. the BC import
/// failed and nothing was posted) releases the items.
/// Journals: CASHRECEIPT (customer receipts), PAYMENT (supplier payments), GENERAL (G/L, petty cash vouchers, transfers).
/// </summary>
public static class Exports
{
    public static readonly string[] Journals = ["CASHRECEIPT", "PAYMENT", "GENERAL"];

    public static string JournalOf(AllocKind k) => k switch
    {
        AllocKind.Customer => "CASHRECEIPT",
        AllocKind.Vendor => "PAYMENT",
        _ => "GENERAL"
    };

    public static string JournalOf(PettyCashEntry e) => e.Kind == PettyKind.Receipt ? "CASHRECEIPT" : "GENERAL";

    /// <summary>Petty cash entries that produce a journal line (top-ups and banking come from the bank side).</summary>
    public static bool Exportable(PettyCashEntry e) => !e.Voided && e.Kind is PettyKind.Receipt or PettyKind.Payment or PettyKind.CountAdjustment;

    public static void MapExportEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/exports").RequireAuthorization(Policies.Ready);

        g.MapGet("", async (ReconDbContext db) =>
        {
            var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.FullName);
            var list = await db.Exports.AsNoTracking().OrderByDescending(e => e.Id).Take(300).ToListAsync();
            return Results.Ok(list.Select(e => new { e.Id, e.Journal, e.FileName, e.Source, e.Lines, e.Total, by = users.GetValueOrDefault(e.ById), e.At, e.Cancelled, e.CancelReason }));
        });

        g.MapPost("", async (ExportBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var journal = (req.Journal ?? "").ToUpperInvariant();
            if (!Journals.Contains(journal)) return Http.Problem("Choose the journal: CASHRECEIPT, PAYMENT or GENERAL.");
            var me = await CurrentUser.GetAsync(p, db);
            if (me is null) return Results.Unauthorized();
            var batch = new ExportBatch { Journal = journal, ById = me.Id };
            if (req.Source == "day")
            {
                var d = await db.Days.FindAsync(req.DayId ?? 0);
                if (d is null) return Http.NotFound("Day statement not found.");
                if (d.Status != DayStatus.Finalised) return Http.Problem("Finalise the day before exporting its journals.");
                var items = (await db.Allocations.Where(a => a.DayId == d.Id && a.ExportId == null && a.Kind != AllocKind.Excluded).ToListAsync())
                    .Where(a => JournalOf(a.Kind) == journal).ToList();
                if (items.Count == 0) return Http.Problem($"Nothing left to export to the {journal} journal for {d.No}.");
                batch.Source = d.No; batch.FileName = $"{Label(journal)} {d.No}.xlsx"; batch.Total = items.Sum(a => a.Amount);
                db.Exports.Add(batch);
                await db.SaveChangesAsync();
                foreach (var a in items) a.ExportId = batch.Id;
            }
            else if (req.Source == "petty")
            {
                if (journal == "PAYMENT") return Http.Problem("Petty cash exports go to the GENERAL or CASHRECEIPT journal.");
                var to = req.To ?? DateOnly.FromDateTime(DateTime.Today);
                var items = (await db.PettyCash.Where(e => e.ExportId == null && !e.Voided && e.Date <= to).ToListAsync())
                    .Where(e => Exportable(e) && JournalOf(e) == journal).ToList();
                if (items.Count == 0) return Http.Problem($"No petty cash entries up to {to:dd MMM yyyy} are waiting for the {journal} journal.");
                var s = await PortalSettings.LoadAsync(db);
                if (string.IsNullOrEmpty(s.PettyCashAccountNo)) return Http.Problem("Set the petty cash account in Administration → Settings first.");
                batch.Source = $"PETTY-{to:yyMMdd}"; batch.FileName = $"{Label(journal)} Petty cash to {to:yyyy-MM-dd}.xlsx"; batch.Total = items.Sum(e => Math.Abs(e.Amount));
                db.Exports.Add(batch);
                await db.SaveChangesAsync();
                foreach (var e in items) e.ExportId = batch.Id;
            }
            else return Http.Problem("Source is day or petty.");
            await db.SaveChangesAsync();
            batch.Lines = (await BuildAsync(db, batch)).Count;
            Audit.Log(db, me.Id, "Export", nameof(ExportBatch), batch.Id.ToString(), $"{batch.FileName}: {batch.Lines} lines, {batch.Total:N2}");
            await db.SaveChangesAsync();
            return Results.Ok(new { batch.Id, batch.FileName, batch.Lines });
        }).RequireAuthorization(Policies.Preparer);

        g.MapGet("/{id:int}/file", async (int id, ReconDbContext db) =>
        {
            var b = await db.Exports.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id);
            if (b is null) return Http.NotFound();
            var lines = await BuildAsync(db, b);
            var s = await PortalSettings.LoadAsync(db);
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == b.ById);
            var template = b.Journal switch { "CASHRECEIPT" => s.CashReceiptTemplate, "PAYMENT" => s.PaymentTemplate, _ => s.GeneralTemplate };
            var batchName = user is null ? s.DefaultBatch : s.BatchFor(user);
            var bytes = XlsxWriter.Write(Label(b.Journal), JournalBuilder.Header, JournalBuilder.Rows(template, batchName, lines).ToList());
            return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", b.FileName);
        });

        g.MapPost("/{id:int}/cancel", async (int id, Endpoints.ReasonBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var b = await db.Exports.FindAsync(id);
            if (b is null) return Http.NotFound();
            if (b.Cancelled) return Http.Conflict("Already cancelled.");
            if (string.IsNullOrWhiteSpace(req.Reason)) return Http.Problem("Give the reason (e.g. the BC import failed; nothing was posted).");
            b.Cancelled = true; b.CancelReason = Text.Cut(req.Reason.Trim(), 500);
            await db.Allocations.Where(a => a.ExportId == id).ExecuteUpdateAsync(x => x.SetProperty(a => a.ExportId, (int?)null));
            await db.PettyCash.Where(e => e.ExportId == id).ExecuteUpdateAsync(x => x.SetProperty(e => e.ExportId, (int?)null));
            Audit.Log(db, p.UserId(), "CancelExport", nameof(ExportBatch), b.Id.ToString(), $"{b.FileName}: {b.CancelReason}");
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(Policies.Preparer);
    }

    private static string Label(string journal) => journal switch { "CASHRECEIPT" => "Cash Receipt Journal", "PAYMENT" => "Payment Journal", _ => "General Journal" };

    /// <summary>The journal lines of an export, rebuilt from its items (so a re-download gives the same file).</summary>
    public static async Task<List<JournalLine>> BuildAsync(ReconDbContext db, ExportBatch b)
    {
        var s = await PortalSettings.LoadAsync(db);
        var names = await db.Parties.AsNoTracking().ToDictionaryAsync(x => x.Kind + ":" + x.No, x => x.Name);
        var result = new List<JournalLine>();

        var allocs = await db.Allocations.AsNoTracking().Where(a => a.ExportId == b.Id).OrderBy(a => a.LineId).ThenBy(a => a.Id).ToListAsync();
        if (allocs.Count > 0)
        {
            var lineIds = allocs.Select(a => a.LineId).Distinct().ToList();
            var lines = await db.StatementLines.AsNoTracking().Where(l => lineIds.Contains(l.Id)).ToDictionaryAsync(l => l.Id);
            var dayIds = allocs.Select(a => a.DayId).Distinct().ToList();
            var days = await db.Days.AsNoTracking().Where(d => dayIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id);
            var accts = await db.BankAccounts.AsNoTracking().ToDictionaryAsync(a => a.Id);
            foreach (var a in allocs)
            {
                var l = lines[a.LineId]; var d = days[a.DayId]; var acct = accts[l.BankAccountId];
                var cur = acct.Currency; var rate = d.ExchangeRate;
                var inflow = l.MoneyIn > 0;
                var ext = Text.Cut(l.Ref ?? l.BankRef ?? "", 35);
                var who = string.Join(" · ", new[] { l.DocNo, string.IsNullOrWhiteSpace(l.Payer) ? l.Ref : l.Payer }.Where(x => !string.IsNullOrWhiteSpace(x)));
                var apps = Applied.Read(a.AppliesJson).Select(x => (x.DocType, x.DocNo, x.Amount)).ToList();
                var onAccount = a.Amount - apps.Sum(x => x.Amount);
                switch (a.Kind)
                {
                    case AllocKind.Customer:
                    {
                        var desc = $"{who} · {names.GetValueOrDefault("C:" + a.AccountNo, a.AccountNo ?? "")}";
                        var ls = JournalBuilder.ReceiptLines(l.TxnDate, l.DocNo, ext, a.AccountNo!, desc, apps, onAccount, cur, rate, "Bank Account", acct.BcBankCode, s.Dim1, s.Dim2);
                        // Money paid back to a customer (refund) is the same line with the opposite sign.
                        result.AddRange(inflow ? ls : ls.Select(x => x with { DocumentType = "Refund", Amount = -x.Amount, AmountLcy = -x.AmountLcy, AppliesToDocType = "", AppliesToDocNo = "" }));
                        break;
                    }
                    case AllocKind.Vendor:
                    {
                        var desc = $"{who} · {names.GetValueOrDefault("V:" + a.AccountNo, a.AccountNo ?? "")}";
                        var ls = JournalBuilder.VendorPaymentLines(l.TxnDate, l.DocNo, ext, a.AccountNo!, desc, apps, onAccount, cur, rate, "Bank Account", acct.BcBankCode, s.Dim1, s.Dim2);
                        result.AddRange(!inflow ? ls : ls.Select(x => x with { DocumentType = "Refund", Amount = -x.Amount, AmountLcy = -x.AmountLcy, AppliesToDocType = "", AppliesToDocNo = "" }));
                        break;
                    }
                    case AllocKind.GlAccount:
                    {
                        var amt = inflow ? -a.Amount : a.Amount;
                        result.Add(new JournalLine(l.TxnDate, "", l.DocNo, "G/L Account", a.AccountNo!, Text.Cut($"{l.Details} {a.Note}".Trim(), 100), amt, cur,
                            JournalBuilder.Lcy(amt, cur, rate), "Bank Account", acct.BcBankCode, "", "", ext, s.Dim1, s.Dim2));
                        break;
                    }
                    case AllocKind.PettyCashTopUp:
                    {
                        // Money out of the bank into petty cash = debit petty cash; cash banked from petty cash = credit petty cash.
                        var amt = inflow ? -a.Amount : a.Amount;
                        result.Add(new JournalLine(l.TxnDate, "", l.DocNo, s.PettyCashAccountType, s.PettyCashAccountNo, Text.Cut(inflow ? $"Petty cash banked {l.DocNo}" : $"Petty cash top-up {l.DocNo}", 100),
                            amt, cur, JournalBuilder.Lcy(amt, cur, rate), "Bank Account", acct.BcBankCode, "", "", ext, s.Dim1, s.Dim2));
                        break;
                    }
                }
            }
        }

        var petty = await db.PettyCash.AsNoTracking().Where(e => e.ExportId == b.Id).OrderBy(e => e.Date).ThenBy(e => e.Id).ToListAsync();
        foreach (var e in petty)
        {
            var apps = Applied.Read(e.AppliesJson).Select(x => (x.DocType, x.DocNo, x.Amount)).ToList();
            var desc = Text.Cut($"{e.No} {e.Party} {e.Description}".Trim(), 100);
            var ext = e.ReceiptNo ?? "";
            switch (e.Kind)
            {
                case PettyKind.Receipt:
                    result.AddRange(JournalBuilder.ReceiptLines(e.Date, e.No, ext, e.AccountNo ?? "", desc, apps, e.Amount - apps.Sum(x => x.Amount), "", null,
                        s.PettyCashAccountType, s.PettyCashAccountNo, s.Dim1, s.Dim2));
                    break;
                case PettyKind.Payment when e.AccountType == "Vendor":
                    result.AddRange(JournalBuilder.VendorPaymentLines(e.Date, e.No, ext, e.AccountNo ?? "", desc, apps, -e.Amount - apps.Sum(x => x.Amount), "", null,
                        s.PettyCashAccountType, s.PettyCashAccountNo, s.Dim1, s.Dim2));
                    break;
                case PettyKind.Payment:
                case PettyKind.CountAdjustment:
                    // Cash out (negative) debits the expense; a count over (positive) credits the difference account.
                    result.Add(new JournalLine(e.Date, "", e.No, "G/L Account", e.AccountNo ?? "", desc, -e.Amount, "", -e.Amount,
                        s.PettyCashAccountType, s.PettyCashAccountNo, "", "", ext, s.Dim1, s.Dim2));
                    break;
            }
        }
        return result;
    }
}
