using System.Security.Claims;
using Abadare.Recon.Web.Auth;
using Abadare.Recon.Web.Data;
using Abadare.Recon.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Abadare.Recon.Web.Endpoints;

public static class LookupEndpoints
{
    public static void MapLookupEndpoints(this IEndpointRouteBuilder app, IWebHostEnvironment env)
    {
        app.MapGet("/api/version", () => Results.Ok(AppVersion.Describe(env)));
        app.MapGet("/api/health", async (ReconDbContext db) =>
        {
            var ok = await db.Database.CanConnectAsync();
            return ok ? Results.Ok(new { status = "ok", version = AppVersion.Version, commit = AppVersion.Commit }) : Results.Json(new { status = "database unavailable" }, statusCode: 503);
        });

        // Everything the screens need for drop-downs. Phones and PINs of users are not included.
        app.MapGet("/api/lookups", async (ReconDbContext db) =>
        {
            var s = await PortalSettings.LoadAsync(db);
            return Results.Ok(new
            {
                accounts = await db.BankAccounts.AsNoTracking().OrderBy(a => a.Name).ToListAsync(),
                users = (await db.Users.AsNoTracking().OrderBy(u => u.FullName).ToListAsync()).Select(u => new { u.Id, name = u.FullName, role = u.Role.ToString(), u.BatchName, active = u.IsActive }),
                parties = await db.Parties.AsNoTracking().OrderBy(x => x.Name).Select(x => new { x.Kind, x.No, x.Name, x.Phone, x.Blocked }).ToListAsync(),
                categories = await db.ExpenseCategories.AsNoTracking().OrderBy(c => c.SortOrder).ThenBy(c => c.Name).ToListAsync(),
                settings = s,
                ledgers = (await db.LedgerUploads.AsNoTracking().Select(u => new { u.Kind, u.UploadedAt }).ToListAsync()).GroupBy(u => u.Kind).Select(g => new { kind = g.Key, at = g.Max(u => u.UploadedAt) })
            });
        }).RequireAuthorization(Policies.Ready);

        // Home page figures.
        app.MapGet("/api/dashboard", async (ReconDbContext db) =>
        {
            var today = DateOnly.FromDateTime(DateTime.Today);
            var accounts = await db.BankAccounts.AsNoTracking().Where(a => a.IsActive).ToListAsync();
            var lastTo = await db.StatementUploads.AsNoTracking().GroupBy(u => u.BankAccountId).Select(g => new { g.Key, to = g.Max(u => u.ToDate) }).ToDictionaryAsync(x => x.Key, x => x.to);
            var openDays = await db.Days.AsNoTracking().Where(d => d.Status == DayStatus.Open).CountAsync();
            var from = today.AddDays(-90);
            var lines = await db.StatementLines.AsNoTracking().Where(l => l.TxnDate >= from).Select(l => new { l.Id, l.BankAccountId, l.MoneyIn, l.MoneyOut, l.Class }).ToListAsync();
            var alloc = (await db.Allocations.AsNoTracking().Where(a => db.StatementLines.Any(l => l.Id == a.LineId && l.TxnDate >= from)).Select(a => new { a.LineId, a.Amount }).ToListAsync())
                .GroupBy(a => a.LineId).ToDictionary(g => g.Key, g => g.Sum(a => a.Amount));
            var unalloc = lines.Where(l => (l.MoneyIn + l.MoneyOut) - alloc.GetValueOrDefault(l.Id) > 0.004m).ToList();
            var pdc = await db.Cheques.AsNoTracking().Where(c => c.Status == "Received").ToListAsync();
            var petty = await PettyCashEndpoints.BalanceAsync(db, null);
            var s = await PortalSettings.LoadAsync(db);
            var notExported = await db.Allocations.AsNoTracking().Where(a => a.ExportId == null && a.Kind != AllocKind.Excluded && db.Days.Any(d => d.Id == a.DayId && d.Status == DayStatus.Finalised)).CountAsync();
            return Results.Ok(new
            {
                statements = accounts.Select(a => new { a.Id, a.Name, a.Currency, a.Purpose, to = lastTo.GetValueOrDefault(a.Id) }),
                openDays,
                unallocated = new { n = unalloc.Count, amountIn = unalloc.Sum(l => l.MoneyIn), amountOut = unalloc.Sum(l => l.MoneyOut) },
                chequesHeld = new { n = pdc.Count, amount = pdc.Sum(c => c.Amount), due = pdc.Count(c => c.ChequeDate <= today.AddDays(s.PdcReminderDays)) },
                banked = await db.Cheques.AsNoTracking().CountAsync(c => c.Status == "Banked"),
                petty = new { balance = petty, @float = s.PettyCashFloat },
                notExported
            });
        }).RequireAuthorization(Policies.Ready);

        // Bell: post-dated cheques due, cheques banked but not cleared, statements missing, petty cash low.
        app.MapGet("/api/notifications", async (ReconDbContext db) =>
        {
            var s = await PortalSettings.LoadAsync(db);
            var today = DateOnly.FromDateTime(DateTime.Today);
            var items = new List<object>();
            var names = await db.Parties.AsNoTracking().Where(x => x.Kind == "C").ToDictionaryAsync(x => x.No, x => x.Name);
            foreach (var c in await db.Cheques.AsNoTracking().Where(c => c.Status == "Received" && c.ChequeDate <= today.AddDays(s.PdcReminderDays)).OrderBy(c => c.ChequeDate).ToListAsync())
                items.Add(new { key = $"pdc:{c.Id}:{c.ChequeDate:yyyyMMdd}", kind = "cheque", title = c.ChequeDate < today ? "Cheque overdue for banking" : c.ChequeDate == today ? "Bank this cheque today" : "Cheque to bank tomorrow",
                    text = $"{c.DraweeBank} cheque {c.ChequeNo} · {names.GetValueOrDefault(c.CustomerNo, c.CustomerNo)} · KES {c.Amount:N2} · dated {c.ChequeDate:dd MMM yyyy}", link = "cheques" });
            foreach (var c in await db.Cheques.AsNoTracking().Where(c => c.Status == "Banked" && c.BankedOn != null && c.BankedOn <= today.AddDays(-3)).ToListAsync())
                items.Add(new { key = $"clear:{c.Id}", kind = "cheque", title = "Banked cheque not yet cleared", text = $"{c.DraweeBank} cheque {c.ChequeNo} banked {c.BankedOn:dd MMM} · KES {c.Amount:N2}", link = "cheques" });
            var prevWorkday = today.AddDays(today.DayOfWeek == DayOfWeek.Monday ? -3 : today.DayOfWeek == DayOfWeek.Sunday ? -2 : -1);
            var lastTo = await db.StatementUploads.AsNoTracking().GroupBy(u => u.BankAccountId).Select(g => new { g.Key, to = g.Max(u => u.ToDate) }).ToDictionaryAsync(x => x.Key, x => x.to);
            foreach (var a in await db.BankAccounts.AsNoTracking().Where(a => a.IsActive).ToListAsync())
                if (lastTo.GetValueOrDefault(a.Id) is not { } to || to < prevWorkday)
                    items.Add(new { key = $"stmt:{a.Id}:{prevWorkday:yyyyMMdd}", kind = "statement", title = "Bank statement to upload", text = $"{a.Name}: latest statement {(lastTo.GetValueOrDefault(a.Id) is { } t ? t.ToString("dd MMM yyyy") : "none yet")}", link = "upload" });
            var bal = await PettyCashEndpoints.BalanceAsync(db, null);
            if (s.PettyCashFloat > 0 && bal < s.PettyCashFloat * 0.25m)
                items.Add(new { key = $"petty:{today:yyyyMMdd}", kind = "petty", title = "Petty cash is low", text = $"Balance KES {bal:N2} of a KES {s.PettyCashFloat:N2} float. Request a top-up.", link = "petty" });
            return Results.Ok(new { items });
        }).RequireAuthorization(Policies.Ready);
    }
}
