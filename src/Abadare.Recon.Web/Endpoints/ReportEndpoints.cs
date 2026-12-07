using Abadare.Recon.Web.Auth;
using Abadare.Recon.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Abadare.Recon.Web.Endpoints;

/// <summary>
/// Bank reconciliation report per account and period: what the statement shows, how each line was accounted for
/// (customer receipts, supplier payments, G/L, petty cash, excluded), what is still unallocated, what is not yet
/// exported to BC, plus cheques received but not banked and cheques banked but not cleared (deposits in transit).
/// </summary>
public static class ReportEndpoints
{
    public static void MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/reports/bankrec", async (ReconDbContext db, string? account, DateOnly? from, DateOnly? to) =>
        {
            var acct = await db.BankAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == account);
            if (acct is null) return Services.Http.Problem("Pick the bank account.");
            var t = to ?? DateOnly.FromDateTime(DateTime.Today);
            var f = from ?? new DateOnly(t.Year, t.Month, 1);
            var lines = await db.StatementLines.AsNoTracking().Where(l => l.BankAccountId == acct.Id && l.TxnDate >= f && l.TxnDate <= t).OrderBy(l => l.TxnDate).ThenBy(l => l.Id).ToListAsync();
            var allocs = await db.Allocations.AsNoTracking().Where(a => db.StatementLines.Any(l => l.Id == a.LineId && l.BankAccountId == acct.Id && l.TxnDate >= f && l.TxnDate <= t)).ToListAsync();
            var byLine = allocs.GroupBy(a => a.LineId).ToDictionary(x => x.Key, x => x.ToList());
            var days = await db.Days.AsNoTracking().Where(d => d.BankAccountId == acct.Id && d.Date >= f && d.Date <= t).ToDictionaryAsync(d => d.Date);
            decimal Done(StatementLine l) => byLine.GetValueOrDefault(l.Id)?.Sum(a => a.Amount) ?? 0;

            var perDay = lines.GroupBy(l => l.TxnDate).OrderBy(x => x.Key).Select(x => new
            {
                date = x.Key, day = days.GetValueOrDefault(x.Key)?.No, status = days.GetValueOrDefault(x.Key)?.Status.ToString() ?? "NotStarted",
                lines = x.Count(), moneyIn = x.Sum(l => l.MoneyIn), moneyOut = x.Sum(l => l.MoneyOut),
                unallocated = x.Sum(l => Math.Max(0, l.MoneyIn + l.MoneyOut - Done(l))),
                notExported = x.SelectMany(l => byLine.GetValueOrDefault(l.Id) ?? []).Where(a => a.ExportId == null && a.Kind != AllocKind.Excluded).Sum(a => a.Amount)
            }).ToList();

            var byKind = allocs.GroupBy(a => (a.Kind, inflow: lines.First(l => l.Id == a.LineId).MoneyIn > 0))
                .Select(x => new { kind = x.Key.Kind.ToString(), direction = x.Key.inflow ? "in" : "out", n = x.Count(), amount = x.Sum(a => a.Amount), exported = x.Where(a => a.ExportId != null).Sum(a => a.Amount) })
                .OrderBy(x => x.direction).ThenBy(x => x.kind).ToList();

            var open = lines.Where(l => l.MoneyIn + l.MoneyOut - Done(l) > 0.004m)
                .Select(l => new { l.Id, l.TxnDate, l.Details, l.MoneyIn, l.MoneyOut, l.DocNo, reference = l.Ref, l.Payer, remaining = l.MoneyIn + l.MoneyOut - Done(l) }).ToList();

            var cheques = await db.Cheques.AsNoTracking().Where(c => (c.Status == "Received") || (c.Status == "Banked" && c.BankAccountId == acct.Id)).OrderBy(c => c.ChequeDate).ToListAsync();
            var names = await db.Parties.AsNoTracking().Where(x => x.Kind == "C").ToDictionaryAsync(x => x.No, x => x.Name);

            return Results.Ok(new
            {
                account = acct, from = f, to = t,
                totals = new
                {
                    lines = lines.Count, moneyIn = lines.Sum(l => l.MoneyIn), moneyOut = lines.Sum(l => l.MoneyOut), net = lines.Sum(l => l.MoneyIn - l.MoneyOut),
                    allocated = allocs.Sum(a => a.Amount), unallocated = open.Sum(l => l.remaining), unallocatedLines = open.Count,
                    notExported = allocs.Where(a => a.ExportId == null && a.Kind != AllocKind.Excluded).Sum(a => a.Amount),
                    daysNotStarted = perDay.Count(d => d.status == "NotStarted"), daysOpen = perDay.Count(d => d.status == "Open")
                },
                perDay, byKind, unallocated = open,
                chequesNotBanked = cheques.Where(c => c.Status == "Received").Select(c => new { c.Id, c.ChequeNo, c.DraweeBank, c.ChequeDate, c.Amount, c.CustomerNo, customer = names.GetValueOrDefault(c.CustomerNo) }),
                depositsInTransit = cheques.Where(c => c.Status == "Banked").Select(c => new { c.Id, c.ChequeNo, c.DraweeBank, c.BankedOn, c.Amount, c.CustomerNo, customer = names.GetValueOrDefault(c.CustomerNo) })
            });
        }).RequireAuthorization(Policies.Ready);
    }
}
