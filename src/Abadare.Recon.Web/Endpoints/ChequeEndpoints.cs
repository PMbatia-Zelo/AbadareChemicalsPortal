using System.Security.Claims;
using Abadare.Recon.Web.Auth;
using Abadare.Recon.Web.Data;
using Abadare.Recon.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Abadare.Recon.Web.Endpoints;

public sealed record ChequeBody(string? CustomerNo, string? Drawer, string? DraweeBank, string? ChequeNo, DateOnly? ChequeDate, DateOnly? ReceivedOn, decimal Amount, string? ForInvoices, string? Note);
public sealed record ChequeStatusBody(string? Status, DateOnly? Date, string? BankAccountId, long? LineId, string? Note);

/// <summary>
/// Cheques register: cheques received from customers (including post-dated ones), banked, then cleared or bounced.
/// Post-dated cheques show under the bell from PdcReminderDays before their date until banked. The receipt itself is
/// posted from the bank statement when the cheque clears (the day statement suggests the cheque's customer).
/// </summary>
public static class ChequeEndpoints
{
    private static readonly Dictionary<string, string[]> Next = new()
    {
        ["Received"] = ["Banked", "Returned", "Cancelled"],
        ["Banked"] = ["Cleared", "Bounced"],
        ["Bounced"] = ["Received", "Returned"],
        ["Cleared"] = [], ["Returned"] = [], ["Cancelled"] = []
    };

    public static void MapChequeEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/cheques").RequireAuthorization(Policies.Ready);

        g.MapGet("", async (ReconDbContext db, string? status, string? customer, DateOnly? from, DateOnly? to) =>
        {
            var q = db.Cheques.AsNoTracking();
            if (!string.IsNullOrEmpty(status)) q = status == "Open" ? q.Where(c => c.Status == "Received" || c.Status == "Banked" || c.Status == "Bounced") : q.Where(c => c.Status == status);
            if (!string.IsNullOrEmpty(customer)) q = q.Where(c => c.CustomerNo == customer);
            if (from is { } f) q = q.Where(c => c.ChequeDate >= f);
            if (to is { } t) q = q.Where(c => c.ChequeDate <= t);
            var list = await q.OrderBy(c => c.ChequeDate).ThenBy(c => c.Id).Take(2000).ToListAsync();
            var names = await db.Parties.AsNoTracking().Where(x => x.Kind == "C").ToDictionaryAsync(x => x.No, x => x.Name);
            var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.FullName);
            var today = DateOnly.FromDateTime(DateTime.Today);
            return Results.Ok(list.Select(c => new
            {
                c.Id, c.CustomerNo, customer = names.GetValueOrDefault(c.CustomerNo), c.Drawer, c.DraweeBank, c.ChequeNo, c.ChequeDate, c.ReceivedOn, c.Amount, c.ForInvoices,
                c.Status, c.BankAccountId, c.BankedOn, c.ClearedOn, c.BouncedOn, c.LineId, c.Note, by = users.GetValueOrDefault(c.CreatedById),
                postDated = c.ChequeDate > c.ReceivedOn, dueToBank = c.Status == "Received" && c.ChequeDate <= today, next = Next.GetValueOrDefault(c.Status) ?? []
            }));
        });

        g.MapPost("", async (ChequeBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var no = (req.CustomerNo ?? "").Trim().ToUpperInvariant();
            if (!await db.Parties.AnyAsync(x => x.Kind == "C" && x.No == no)) return Http.Problem("Pick the customer.");
            if (string.IsNullOrWhiteSpace(req.ChequeNo) || string.IsNullOrWhiteSpace(req.DraweeBank)) return Http.Problem("Enter the cheque number and the bank it is drawn on.");
            if (req.ChequeDate is not { } cd) return Http.Problem("Enter the date on the cheque.");
            if (req.Amount <= 0) return Http.Problem("Enter the amount.");
            var chequeNo = req.ChequeNo.Trim();
            var bank = req.DraweeBank.Trim();
            if (await db.Cheques.AnyAsync(c => c.ChequeNo == chequeNo && c.DraweeBank == bank && c.Status != "Cancelled"))
                return Http.Conflict($"{bank} cheque {chequeNo} is already in the register.");
            var c = new Cheque
            {
                CustomerNo = no, Drawer = Text.Cut((req.Drawer ?? "").Trim(), 200), DraweeBank = Text.Cut(bank, 100), ChequeNo = Text.Cut(chequeNo, 30), ChequeDate = cd,
                ReceivedOn = req.ReceivedOn ?? DateOnly.FromDateTime(DateTime.Today), Amount = Math.Round(req.Amount, 2),
                ForInvoices = string.IsNullOrWhiteSpace(req.ForInvoices) ? null : Text.Cut(req.ForInvoices.Trim(), 300), Note = string.IsNullOrWhiteSpace(req.Note) ? null : Text.Cut(req.Note.Trim(), 500),
                CreatedById = p.UserId()
            };
            db.Cheques.Add(c);
            await db.SaveChangesAsync();
            Audit.Log(db, p.UserId(), "ChequeReceived", nameof(Cheque), c.Id.ToString(), $"{c.DraweeBank} {c.ChequeNo} {c.CustomerNo} {c.Amount:N2} dated {c.ChequeDate:dd MMM yyyy}");
            await db.SaveChangesAsync();
            return Results.Ok(new { c.Id });
        }).RequireAuthorization(Policies.Preparer);

        g.MapPost("/{id:int}/status", async (int id, ChequeStatusBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var c = await db.Cheques.FindAsync(id);
            if (c is null) return Http.NotFound();
            var to = req.Status ?? "";
            if (!(Next.GetValueOrDefault(c.Status) ?? []).Contains(to)) return Http.Problem($"A {c.Status.ToLowerInvariant()} cheque cannot be marked {to.ToLowerInvariant()}.");
            var date = req.Date ?? DateOnly.FromDateTime(DateTime.Today);
            switch (to)
            {
                case "Banked":
                    if (date < c.ChequeDate) return Http.Problem($"This cheque is dated {c.ChequeDate:dd MMM yyyy}. It cannot be banked before its date.");
                    if (string.IsNullOrEmpty(req.BankAccountId) || await db.BankAccounts.FindAsync(req.BankAccountId) is null) return Http.Problem("Pick the account it was banked into.");
                    c.BankAccountId = req.BankAccountId; c.BankedOn = date;
                    break;
                case "Cleared":
                    c.ClearedOn = date; c.LineId = req.LineId;
                    break;
                case "Bounced":
                    if (string.IsNullOrWhiteSpace(req.Note)) return Http.Problem("Give the reason the cheque was returned unpaid.");
                    c.BouncedOn = date;
                    break;
                case "Received":
                    c.BankAccountId = null; c.BankedOn = null;
                    break;
                case "Returned" or "Cancelled":
                    if (string.IsNullOrWhiteSpace(req.Note)) return Http.Problem("Give the reason.");
                    break;
            }
            var from = c.Status;
            c.Status = to; c.StatusById = p.UserId(); c.StatusAt = DateTimeOffset.UtcNow;
            if (!string.IsNullOrWhiteSpace(req.Note)) c.Note = Text.Cut($"{c.Note} | {date:dd MMM}: {req.Note.Trim()}".Trim(' ', '|'), 500);
            Audit.Log(db, p.UserId(), "ChequeStatus", nameof(Cheque), c.Id.ToString(), $"{c.DraweeBank} {c.ChequeNo}: {from} → {to} {date:dd MMM yyyy} {req.Note}");
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(Policies.Preparer);
    }
}
