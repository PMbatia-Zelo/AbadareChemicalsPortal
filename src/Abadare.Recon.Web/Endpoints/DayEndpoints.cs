using System.Security.Claims;
using Abadare.Recon.Core.Matching;
using Abadare.Recon.Web.Auth;
using Abadare.Recon.Web.Data;
using Abadare.Recon.Web.Services;
using Microsoft.EntityFrameworkCore;
using CoreParty = Abadare.Recon.Core.Matching.Party;
using CoreLink = Abadare.Recon.Core.Matching.PayerLink;

namespace Abadare.Recon.Web.Endpoints;

public sealed record NewDayBody(string? AccountId, DateOnly? Date);
public sealed record DayUpdateBody(decimal? ExchangeRate, string? Notes);
public sealed record AllocBody(long LineId, string? Kind, string? AccountNo, decimal Amount, List<AppliedDoc>? Applies, string? Note, string? Basis);
public sealed record ReasonBody(string? Reason);

/// <summary>
/// Daily statements: the accountant opens one bank account's day, the portal lists the day's statement lines with a
/// suggested customer / vendor and the invoices each pays; the accountant confirms or changes each one (or allocates it to
/// a G/L account, petty cash, or excludes it with a reason), finalises the day, and exports the BC journals.
/// No review step (Abadare: no approval workflow); the Internal Auditor sees everything read-only.
/// </summary>
public static class DayEndpoints
{
    public static void MapDayEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/days").RequireAuthorization(Policies.Ready);

        g.MapGet("", async (ReconDbContext db, string? account, DateOnly? from, DateOnly? to) =>
        {
            var f = from ?? DateOnly.FromDateTime(DateTime.Today.AddDays(-31));
            var t = to ?? DateOnly.FromDateTime(DateTime.Today);
            var days = await db.Days.AsNoTracking().Where(d => d.Date >= f && d.Date <= t && (account == null || account == "" || d.BankAccountId == account))
                .OrderByDescending(d => d.Date).ThenBy(d => d.BankAccountId).ToListAsync();
            var lines = await db.StatementLines.AsNoTracking().Where(l => l.TxnDate >= f && l.TxnDate <= t && (account == null || account == "" || l.BankAccountId == account))
                .Select(l => new { l.Id, l.BankAccountId, l.TxnDate, l.MoneyIn, l.MoneyOut }).ToListAsync();
            var alloc = (await db.Allocations.AsNoTracking().Where(a => db.StatementLines.Any(l => l.Id == a.LineId && l.TxnDate >= f && l.TxnDate <= t))
                .Select(a => new { a.LineId, a.Amount }).ToListAsync()).GroupBy(a => a.LineId).ToDictionary(x => x.Key, x => x.Sum(a => a.Amount));
            var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.FullName);
            var byDay = lines.GroupBy(l => (l.BankAccountId, l.TxnDate)).ToDictionary(x => x.Key, x => x.ToList());
            object Row(string acct, DateOnly date, DayStatement? d)
            {
                var ls = byDay.GetValueOrDefault((acct, date)) ?? [];
                var open = ls.Where(l => l.MoneyIn + l.MoneyOut - alloc.GetValueOrDefault(l.Id) > 0.004m).ToList();
                return new
                {
                    id = d?.Id, no = d?.No, account = acct, date, status = d?.Status.ToString() ?? "NotStarted", preparer = d is null ? null : users.GetValueOrDefault(d.PreparerId),
                    lines = ls.Count, moneyIn = ls.Sum(l => l.MoneyIn), moneyOut = ls.Sum(l => l.MoneyOut),
                    unallocated = open.Count, unallocatedAmount = open.Sum(l => l.MoneyIn + l.MoneyOut - alloc.GetValueOrDefault(l.Id))
                };
            }
            var started = days.ToDictionary(d => (d.BankAccountId, d.Date));
            var rows = byDay.Keys.Union(started.Keys).OrderByDescending(k => k.Item2).ThenBy(k => k.Item1).Select(k => Row(k.Item1, k.Item2, started.GetValueOrDefault(k))).ToList();
            return Results.Ok(rows);
        });

        g.MapPost("", async (NewDayBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            if (req.Date is not { } date || string.IsNullOrEmpty(req.AccountId)) return Http.Problem("Pick the bank account and the date.");
            var acct = await db.BankAccounts.FindAsync(req.AccountId);
            if (acct is null) return Http.Problem("Bank account not found.");
            var existing = await db.Days.FirstOrDefaultAsync(d => d.BankAccountId == acct.Id && d.Date == date);
            if (existing is not null) return Results.Ok(new { existing.Id });
            if (!await db.StatementLines.AnyAsync(l => l.BankAccountId == acct.Id && l.TxnDate == date))
                return Http.Problem($"No statement lines for {acct.Name} on {date:dd MMM yyyy}. Upload the statement first.");
            var d = new DayStatement { No = $"DS-{acct.Id}-{date:yyMMdd}", BankAccountId = acct.Id, Date = date, PreparerId = p.UserId(), Status = DayStatus.Open };
            db.Days.Add(d);
            await db.SaveChangesAsync();
            Audit.Log(db, p.UserId(), "OpenDay", nameof(DayStatement), d.Id.ToString(), d.No);
            await db.SaveChangesAsync();
            return Results.Ok(new { d.Id });
        }).RequireAuthorization(Policies.Preparer);

        g.MapGet("/{id:int}", async (int id, ReconDbContext db) =>
        {
            var d = await db.Days.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (d is null) return Http.NotFound("Day statement not found.");
            var acct = await db.BankAccounts.AsNoTracking().FirstAsync(a => a.Id == d.BankAccountId);
            var ctx = await MatchContext.LoadAsync(db);
            var lines = await db.StatementLines.AsNoTracking().Where(l => l.BankAccountId == d.BankAccountId && l.TxnDate == d.Date).OrderBy(l => l.Id).ToListAsync();
            var ids = lines.Select(l => l.Id).ToList();
            var allocs = await db.Allocations.AsNoTracking().Where(a => ids.Contains(a.LineId)).OrderBy(a => a.Id).ToListAsync();
            var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.FullName);
            var exports = await db.Exports.AsNoTracking().Where(e => e.Source == d.No).OrderByDescending(e => e.Id).ToListAsync();
            var rows = lines.Select(l =>
            {
                var la = allocs.Where(a => a.LineId == l.Id).ToList();
                var amount = l.MoneyIn + l.MoneyOut;
                var remaining = amount - la.Sum(a => a.Amount);
                var sug = remaining > 0.004m && d.Status == DayStatus.Open ? ctx.Suggest(l, acct, remaining) : null;
                return new
                {
                    l.Id, l.TxnDate, l.ValueDate, l.Details, l.MoneyIn, l.MoneyOut, l.DocNo, l.BankRef, reference = l.Ref, l.Channel, l.Phone, l.Payer, cls = l.Class, l.PairedLineId,
                    remaining = Math.Max(0, remaining),
                    allocations = la.Select(a => new
                    {
                        a.Id, kind = a.Kind.ToString(), a.AccountNo, name = ctx.NameOf(a.Kind, a.AccountNo), a.Amount, applies = Applied.Read(a.AppliesJson), a.Note, a.Basis,
                        by = users.GetValueOrDefault(a.ById), a.At, exported = a.ExportId != null
                    }),
                    suggestion = sug
                };
            }).ToList();
            return Results.Ok(new
            {
                day = new { d.Id, d.No, d.BankAccountId, d.Date, status = d.Status.ToString(), preparer = users.GetValueOrDefault(d.PreparerId), d.ExchangeRate, d.Notes, d.FinalisedAt, finalisedBy = d.FinalisedById is int f ? users.GetValueOrDefault(f) : null },
                account = acct, lines = rows,
                totals = new
                {
                    moneyIn = lines.Sum(l => l.MoneyIn), moneyOut = lines.Sum(l => l.MoneyOut), allocated = allocs.Sum(a => a.Amount),
                    unallocated = rows.Sum(r => r.remaining), open = rows.Count(r => r.remaining > 0.004m),
                    byKind = allocs.GroupBy(a => a.Kind.ToString()).Select(x => new { kind = x.Key, n = x.Count(), amount = x.Sum(a => a.Amount) }),
                    toExport = allocs.Where(a => a.ExportId == null && a.Kind != AllocKind.Excluded).GroupBy(a => Exports.JournalOf(a.Kind)).Select(x => new { journal = x.Key, n = x.Count(), amount = x.Sum(a => a.Amount) })
                },
                exports = exports.Select(e => new { e.Id, e.Journal, e.FileName, e.Lines, e.Total, by = users.GetValueOrDefault(e.ById), e.At, e.Cancelled, e.CancelReason })
            });
        });

        g.MapPut("/{id:int}", async (int id, DayUpdateBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var d = await db.Days.FindAsync(id);
            if (d is null) return Http.NotFound();
            if (d.Status != DayStatus.Open) return Http.Conflict("Reopen the day to change it.");
            if (req.ExchangeRate is < 0) return Http.Problem("The exchange rate cannot be negative.");
            d.ExchangeRate = req.ExchangeRate is 0 ? null : req.ExchangeRate;
            d.Notes = req.Notes is null ? d.Notes : Text.Cut(req.Notes.Trim(), 2000);
            Audit.Log(db, p.UserId(), "UpdateDay", nameof(DayStatement), d.Id.ToString(), $"rate {d.ExchangeRate}");
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(Policies.Preparer);

        g.MapPost("/{id:int}/allocations", async (int id, AllocBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var d = await db.Days.FindAsync(id);
            if (d is null) return Http.NotFound();
            if (d.Status != DayStatus.Open) return Http.Conflict("This day is finalised. Reopen it to change allocations.");
            var line = await db.StatementLines.FindAsync(req.LineId);
            if (line is null || line.BankAccountId != d.BankAccountId || line.TxnDate != d.Date) return Http.Problem("That line is not on this day's statement.");
            if (!Enum.TryParse<AllocKind>(req.Kind, out var kind)) return Http.Problem("Choose what the line is.");
            var error = await AddAllocationAsync(db, d, line, kind, req.AccountNo, req.Amount, req.Applies, req.Note, req.Basis ?? "Manual", p.UserId());
            if (error is not null) return Http.Problem(error);
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(Policies.Preparer);

        g.MapDelete("/{id:int}/allocations/{aid:long}", async (int id, long aid, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var d = await db.Days.FindAsync(id);
            var a = await db.Allocations.FindAsync(aid);
            if (d is null || a is null || a.DayId != id) return Http.NotFound();
            if (d.Status != DayStatus.Open) return Http.Conflict("This day is finalised. Reopen it to change allocations.");
            if (a.ExportId is not null) return Http.Conflict("This allocation was exported to BC. Cancel that export first.");
            db.Allocations.Remove(a);
            Audit.Log(db, p.UserId(), "RemoveAllocation", nameof(Allocation), a.Id.ToString(), $"{d.No} line {a.LineId}: {a.Kind} {a.AccountNo} {a.Amount:N2}");
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(Policies.Preparer);

        // Accept every suggestion on lines not yet allocated (the accountant still sees and can change each one).
        g.MapPost("/{id:int}/accept-suggestions", async (int id, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var d = await db.Days.FindAsync(id);
            if (d is null) return Http.NotFound();
            if (d.Status != DayStatus.Open) return Http.Conflict("This day is finalised.");
            var acct = await db.BankAccounts.AsNoTracking().FirstAsync(a => a.Id == d.BankAccountId);
            var ctx = await MatchContext.LoadAsync(db);
            var lines = await db.StatementLines.Where(l => l.BankAccountId == d.BankAccountId && l.TxnDate == d.Date).OrderBy(l => l.Id).ToListAsync();
            var ids = lines.Select(l => l.Id).ToList();
            var done = (await db.Allocations.AsNoTracking().Where(a => ids.Contains(a.LineId)).Select(a => new { a.LineId, a.Amount }).ToListAsync())
                .GroupBy(a => a.LineId).ToDictionary(x => x.Key, x => x.Sum(a => a.Amount));
            var n = 0;
            foreach (var l in lines)
            {
                var remaining = l.MoneyIn + l.MoneyOut - done.GetValueOrDefault(l.Id);
                if (remaining <= 0.004m) continue;
                var s = ctx.Suggest(l, acct, remaining);
                if (s is null || s.Kind is null) continue;
                var err = await AddAllocationAsync(db, d, l, Enum.Parse<AllocKind>(s.Kind), s.AccountNo, remaining, s.Applies, s.Note, s.Basis, p.UserId());
                if (err is null)
                {
                    n++;
                    // Later lines of the same customer see these invoices as already applied.
                    ctx.Consume(s.Kind, s.Applies);
                }
            }
            await db.SaveChangesAsync();
            return Results.Ok(new { accepted = n });
        }).RequireAuthorization(Policies.Preparer);

        g.MapPost("/{id:int}/finalise", async (int id, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var d = await db.Days.FindAsync(id);
            if (d is null) return Http.NotFound();
            if (d.Status != DayStatus.Open) return Http.Conflict("Already finalised.");
            var acct = await db.BankAccounts.AsNoTracking().FirstAsync(a => a.Id == d.BankAccountId);
            var lines = await db.StatementLines.AsNoTracking().Where(l => l.BankAccountId == d.BankAccountId && l.TxnDate == d.Date).Select(l => new { l.Id, amt = l.MoneyIn + l.MoneyOut }).ToListAsync();
            var ids = lines.Select(l => l.Id).ToList();
            var done = (await db.Allocations.AsNoTracking().Where(a => ids.Contains(a.LineId)).Select(a => new { a.LineId, a.Amount }).ToListAsync())
                .GroupBy(a => a.LineId).ToDictionary(x => x.Key, x => x.Sum(a => a.Amount));
            var open = lines.Count(l => l.amt - done.GetValueOrDefault(l.Id) > 0.004m);
            if (open > 0) return Http.Problem($"{open} line(s) still have an amount not allocated. Allocate them, or exclude them with a reason.");
            if (acct.Currency != "" && d.ExchangeRate is null
                && await db.Allocations.AnyAsync(a => a.DayId == d.Id && a.Kind != AllocKind.Excluded))
                return Http.Problem($"Enter the {acct.Currency} exchange rate for the day (KES per 1 {acct.Currency}) so the journal has Amount (LCY).");
            d.Status = DayStatus.Finalised; d.FinalisedAt = DateTimeOffset.UtcNow; d.FinalisedById = p.UserId();
            Audit.Log(db, p.UserId(), "FinaliseDay", nameof(DayStatement), d.Id.ToString(), d.No);
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(Policies.Preparer);

        g.MapPost("/{id:int}/reopen", async (int id, ReasonBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var d = await db.Days.FindAsync(id);
            if (d is null) return Http.NotFound();
            if (d.Status != DayStatus.Finalised) return Http.Conflict("The day is not finalised.");
            if (string.IsNullOrWhiteSpace(req.Reason)) return Http.Problem("Give the reason for reopening.");
            if (await db.Allocations.AnyAsync(a => a.DayId == id && a.ExportId != null))
                return Http.Conflict("Journals from this day were exported to BC. Cancel those exports first (only if they were not posted in BC).");
            d.Status = DayStatus.Open; d.FinalisedAt = null; d.FinalisedById = null;
            Audit.Log(db, p.UserId(), "ReopenDay", nameof(DayStatement), d.Id.ToString(), $"{d.No}: {req.Reason.Trim()}");
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(Policies.Preparer);
    }

    /// <summary>Validates and adds one allocation, and remembers the payer for customer / vendor lines. Returns an error or null.</summary>
    public static async Task<string?> AddAllocationAsync(ReconDbContext db, DayStatement d, StatementLine line, AllocKind kind, string? accountNo, decimal amount,
        List<AppliedDoc>? applies, string? note, string basis, int userId)
    {
        amount = Math.Round(amount, 2);
        if (amount <= 0) return "Enter an amount above zero.";
        var already = (await db.Allocations.Where(a => a.LineId == line.Id).Select(a => a.Amount).ToListAsync()).Sum();
        // Pending (not yet saved) allocations on the same line, e.g. during Accept suggestions.
        already += db.ChangeTracker.Entries<Allocation>().Where(e => e.State == EntityState.Added && e.Entity.LineId == line.Id).Sum(e => e.Entity.Amount);
        var lineAmount = line.MoneyIn + line.MoneyOut;
        if (amount > lineAmount - already + 0.004m) return $"Only {lineAmount - already:N2} of this line is left to allocate.";
        accountNo = string.IsNullOrWhiteSpace(accountNo) ? null : accountNo.Trim().ToUpperInvariant();
        applies = (applies ?? []).Where(a => a.Amount != 0 && !string.IsNullOrWhiteSpace(a.DocNo)).Select(a => a with { DocNo = a.DocNo.Trim(), Amount = Math.Round(a.Amount, 2) }).ToList();
        switch (kind)
        {
            case AllocKind.Customer or AllocKind.Vendor:
            {
                var pk = kind == AllocKind.Customer ? "C" : "V";
                if (accountNo is null || !await db.Parties.AnyAsync(x => x.Kind == pk && x.No == accountNo))
                    return $"Pick the {(pk == "C" ? "customer" : "vendor")}.";
                if (applies.Any(a => a.Amount < 0)) return "Applied amounts must be positive.";
                if (applies.Sum(a => a.Amount) > amount + 0.004m) return "The invoices applied add up to more than the amount.";
                break;
            }
            case AllocKind.GlAccount:
                if (accountNo is null) return "Enter the G/L account no.";
                applies = [];
                break;
            case AllocKind.PettyCashTopUp:
                if (string.IsNullOrEmpty((await PortalSettings.LoadAsync(db)).PettyCashAccountNo)) return "Set the petty cash account in Administration → Settings first.";
                applies = []; accountNo = null;
                break;
            case AllocKind.Excluded:
                if (string.IsNullOrWhiteSpace(note)) return "Give the reason for excluding the line (e.g. reversal, already posted in BC).";
                applies = []; accountNo = null;
                break;
        }
        var a = new Allocation
        {
            DayId = d.Id, LineId = line.Id, Kind = kind, AccountNo = accountNo, Amount = amount, AppliesJson = Applied.Write(applies),
            Note = string.IsNullOrWhiteSpace(note) ? null : Text.Cut(note.Trim(), 500), Basis = Text.Cut(basis, 20), ById = userId
        };
        db.Allocations.Add(a);
        if (kind is AllocKind.Customer or AllocKind.Vendor && accountNo is not null)
        {
            var pk = kind == AllocKind.Customer ? "C" : "V";
            foreach (var key in ReceiptMatcher.LinkKeys(line.Phone, line.Ref, line.Payer).Select(k => Text.Cut(k, 120)))
            {
                var link = await db.PayerLinks.FirstOrDefaultAsync(x => x.Kind == pk && x.Key == key)
                    ?? db.ChangeTracker.Entries<Data.PayerLink>().Select(e => e.Entity).FirstOrDefault(x => x.Kind == pk && x.Key == key);
                if (link is null) db.PayerLinks.Add(new Data.PayerLink { Kind = pk, Key = key, PartyNo = accountNo, ById = userId });
                else if (link.PartyNo != accountNo) { link.PartyNo = accountNo; link.ById = userId; link.At = DateTimeOffset.UtcNow; }
            }
        }
        Audit.Log(db, userId, "Allocate", nameof(Allocation), line.Id.ToString(), $"{d.No} {line.DocNo}: {kind} {accountNo} {amount:N2}{(applies.Count > 0 ? " → " + string.Join(", ", applies.Select(x => $"{x.DocNo} {x.Amount:N2}")) : "")} ({basis})");
        return null;
    }
}

/// <summary>A suggestion shown on a line: what it is, the party and the invoices; the accountant confirms or changes it.</summary>
public sealed record LineSuggestion(string? Kind, string? AccountNo, string? Name, List<AppliedDoc> Applies, decimal OnAccount, string Basis, string Note);

/// <summary>Everything the matcher needs, loaded once per request.</summary>
public sealed class MatchContext
{
    private List<CoreParty> _customers = [], _vendors = [];
    private Dictionary<string, string> _cName = new(), _vName = new();
    private List<OpenDoc> _cDocs = [], _vDocs = [];
    private List<CoreLink> _cLinks = [], _vLinks = [];
    private List<Cheque> _banked = [];

    public static async Task<MatchContext> LoadAsync(ReconDbContext db)
    {
        var c = new MatchContext();
        var parties = await db.Parties.AsNoTracking().Where(x => !x.Blocked).ToListAsync();
        c._customers = parties.Where(x => x.Kind == "C").Select(x => new CoreParty(x.No, x.Name)).ToList();
        c._vendors = parties.Where(x => x.Kind == "V").Select(x => new CoreParty(x.No, x.Name)).ToList();
        c._cName = c._customers.GroupBy(x => x.No).ToDictionary(g => g.Key, g => g.First().Name);
        c._vName = c._vendors.GroupBy(x => x.No).ToDictionary(g => g.Key, g => g.First().Name);
        var usedC = await StatementEndpoints.AppliedSoFar(db, "C");
        var usedV = await StatementEndpoints.AppliedSoFar(db, "V");
        var entries = await db.OpenEntries.AsNoTracking().ToListAsync();
        c._cDocs = entries.Where(e => e.Kind == "C").Select(e => Doc(e, StatementEndpoints.Left(e.Remaining, usedC.GetValueOrDefault(e.DocNo)))).Where(o => o.Remaining > 0).ToList();
        c._vDocs = entries.Where(e => e.Kind == "V").Select(e => Doc(e, -StatementEndpoints.Left(e.Remaining, usedV.GetValueOrDefault(e.DocNo)))).Where(o => o.Remaining > 0).ToList();
        var links = await db.PayerLinks.AsNoTracking().OrderBy(l => l.At).ToListAsync();
        c._cLinks = links.Where(l => l.Kind == "C").Select(l => new CoreLink(l.Key, l.PartyNo)).ToList();
        c._vLinks = links.Where(l => l.Kind == "V").Select(l => new CoreLink(l.Key, l.PartyNo)).ToList();
        c._banked = await db.Cheques.AsNoTracking().Where(x => x.Status == "Banked").ToListAsync();
        return c;
    }

    private static OpenDoc Doc(OpenEntry e, decimal left) => new(e.PartyNo, e.DocType, e.DocNo, e.PostingDate, e.DueDate, left, e.ExternalDocNo, e.Currency);

    public string? NameOf(AllocKind k, string? no) => no is null ? null : k == AllocKind.Customer ? _cName.GetValueOrDefault(no) : k == AllocKind.Vendor ? _vName.GetValueOrDefault(no) : null;

    /// <summary>Marks invoices applied by an accepted suggestion, so the next line does not suggest them again.</summary>
    public void Consume(string kind, List<AppliedDoc> applies)
    {
        var list = kind == nameof(AllocKind.Vendor) ? _vDocs : _cDocs;
        foreach (var a in applies)
        {
            var i = list.FindIndex(o => o.DocNo == a.DocNo);
            if (i >= 0) list[i] = list[i] with { Remaining = list[i].Remaining - a.Amount };
        }
        list.RemoveAll(o => o.Remaining <= 0.004m);
    }

    public LineSuggestion? Suggest(StatementLine l, BankAccount acct, decimal amount)
    {
        // A reversal and the receipt it takes back: exclude both (they net to nil on the statement).
        if (l.Class is "Reversal" or "Reversed")
            return new LineSuggestion(nameof(AllocKind.Excluded), null, null, [], 0, "Reversal", "Reversal pair (nets to nil)");

        if (l.MoneyIn > 0)
        {
            // A cheque deposit clearing: a banked cheque with the same amount (and its number in the narration if possible).
            if (l.Channel.Contains("Cheque", StringComparison.OrdinalIgnoreCase))
            {
                var cq = _banked.Where(c => c.Amount == l.MoneyIn && (c.BankAccountId == null || c.BankAccountId == acct.Id))
                    .OrderByDescending(c => l.Details.Contains(c.ChequeNo.TrimStart('0'), StringComparison.Ordinal)).FirstOrDefault();
                if (cq is not null)
                {
                    var (apps, rest) = ReceiptMatcher.Allocate(amount, _cDocs.Where(o => o.PartyNo == cq.CustomerNo));
                    return new LineSuggestion(nameof(AllocKind.Customer), cq.CustomerNo, _cName.GetValueOrDefault(cq.CustomerNo), Apps(apps), rest, "Cheque",
                        $"Banked cheque {cq.ChequeNo} of {cq.CustomerNo} for the same amount");
                }
            }
            if (acct.Purpose is "RECEIPTS" or "BOTH")
            {
                var s = ReceiptMatcher.Suggest(amount, l.Ref, l.Details, l.Phone, l.Payer, _customers, _cDocs, _cLinks);
                return s.PartyNo is null ? new LineSuggestion(null, null, null, [], amount, "None", s.Explanation)
                    : new LineSuggestion(nameof(AllocKind.Customer), s.PartyNo, _cName.GetValueOrDefault(s.PartyNo), Apps(s.Applications), s.OnAccount, s.Basis.ToString(), s.Explanation);
            }
            return null;
        }
        if (acct.Purpose is "PAYMENTS" or "BOTH")
        {
            var s = ReceiptMatcher.Suggest(amount, l.Ref, l.Details, l.Phone, l.Payer, _vendors, _vDocs, _vLinks);
            return s.PartyNo is null ? new LineSuggestion(null, null, null, [], amount, "None", s.Explanation.Replace("customer", "vendor"))
                : new LineSuggestion(nameof(AllocKind.Vendor), s.PartyNo, _vName.GetValueOrDefault(s.PartyNo), Apps(s.Applications), s.OnAccount, s.Basis.ToString(), s.Explanation.Replace("customer", "vendor"));
        }
        return null;
    }

    private static List<AppliedDoc> Apps(IEnumerable<Application> a) => a.Select(x => new AppliedDoc(x.DocType, x.DocNo, x.Amount)).ToList();
}
