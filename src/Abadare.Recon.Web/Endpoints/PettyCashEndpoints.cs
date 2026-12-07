using System.Security.Claims;
using System.Text.Json;
using Abadare.Recon.Web.Auth;
using Abadare.Recon.Web.Data;
using Abadare.Recon.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Abadare.Recon.Web.Endpoints;

public sealed record PettyBody(DateOnly? Date, string? Kind, decimal Amount, string? Party, string? AccountType, string? AccountNo, string? Description,
    List<AppliedDoc>? Applies, string? ReceiptNo, bool? VatIncluded, decimal? WithholdingTax, string? Category);
public sealed record CountBody(DateOnly? Date, decimal Counted, Dictionary<string, int>? Denominations, string? Reason);

/// <summary>
/// Petty cash book (Abadare, built in release 1.0): cash received from customers, payment vouchers to sundry suppliers or
/// vendors, top-ups from the bank and cash banked, and cash counts with the difference posted. No approval step.
/// Journals: customer receipts → Cash Receipt Journal (customer vs petty cash, applied to invoices);
/// payment vouchers and count differences → General Journal (expense G/L or vendor vs petty cash).
/// Top-ups and banking are posted from the bank statement side (day statement line allocated to petty cash).
/// </summary>
public static class PettyCashEndpoints
{
    public const long MaxAttachment = 5 * 1024 * 1024;

    /// <summary>Petty cash balance from the book (all entries up to a date, voided ones excluded).</summary>
    public static async Task<decimal> BalanceAsync(ReconDbContext db, DateOnly? upTo) =>
        (await db.PettyCash.AsNoTracking().Where(e => !e.Voided && (upTo == null || e.Date <= upTo)).Select(e => e.Amount).ToListAsync()).Sum();

    public static void MapPettyCashEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/petty").RequireAuthorization(Policies.Ready);

        g.MapGet("", async (ReconDbContext db, DateOnly? from, DateOnly? to) =>
        {
            var t = to ?? DateOnly.FromDateTime(DateTime.Today);
            var f = from ?? new DateOnly(t.Year, t.Month, 1);
            var opening = await BalanceAsync(db, f.AddDays(-1));
            var list = await db.PettyCash.AsNoTracking().Where(e => e.Date >= f && e.Date <= t).OrderBy(e => e.Date).ThenBy(e => e.Id)
                .Select(e => new { e.Id, e.No, e.Date, kind = e.Kind.ToString(), e.Amount, e.Party, e.AccountType, e.AccountNo, e.Description, e.AppliesJson, e.ReceiptNo,
                    e.VatIncluded, e.WithholdingTax, e.ExpenseCategory, hasAttachment = e.Attachment != null, e.AttachmentName, e.Voided, e.VoidReason, e.ById, e.At, e.ExportId }).ToListAsync();
            var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.FullName);
            var run = opening;
            var rows = list.Select(e =>
            {
                if (!e.Voided) run += e.Amount;
                return new
                {
                    e.Id, e.No, e.Date, e.kind, e.Amount, e.Party, e.AccountType, e.AccountNo, e.Description, applies = Applied.Read(e.AppliesJson), e.ReceiptNo, e.VatIncluded,
                    e.WithholdingTax, e.ExpenseCategory, e.hasAttachment, e.AttachmentName, e.Voided, e.VoidReason, by = users.GetValueOrDefault(e.ById), e.At,
                    exported = e.ExportId != null, balance = run
                };
            }).ToList();
            var s = await PortalSettings.LoadAsync(db);
            var lastCount = await db.CashCounts.AsNoTracking().OrderByDescending(c => c.Date).ThenByDescending(c => c.Id).FirstOrDefaultAsync();
            var waiting = (await db.PettyCash.AsNoTracking().Where(e => e.ExportId == null && !e.Voided).ToListAsync()).Where(e => Exports.Exportable(e))
                .GroupBy(e => Exports.JournalOf(e)).Select(x => new { journal = x.Key, n = x.Count(), amount = x.Sum(e => Math.Abs(e.Amount)) });
            return Results.Ok(new
            {
                from = f, to = t, opening, closing = run, balance = await BalanceAsync(db, null), @float = s.PettyCashFloat,
                account = new { type = s.PettyCashAccountType, no = s.PettyCashAccountNo }, lastCount, waiting, entries = rows,
                totals = new
                {
                    receipts = rows.Where(r => !r.Voided && r.kind == "Receipt").Sum(r => r.Amount),
                    payments = -rows.Where(r => !r.Voided && r.kind == "Payment").Sum(r => r.Amount),
                    topUps = rows.Where(r => !r.Voided && r.kind == "TopUp").Sum(r => r.Amount),
                    banked = -rows.Where(r => !r.Voided && r.kind == "Banking").Sum(r => r.Amount),
                    byCategory = rows.Where(r => !r.Voided && r.kind == "Payment").GroupBy(r => r.ExpenseCategory ?? r.AccountNo ?? "").Select(x => new { category = x.Key, amount = -x.Sum(r => r.Amount) })
                }
            });
        });

        g.MapPost("", async (PettyBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            if (!Enum.TryParse<PettyKind>(req.Kind, out var kind) || kind == PettyKind.CountAdjustment) return Http.Problem("Choose: Receipt, Payment, TopUp or Banking.");
            var date = req.Date ?? DateOnly.FromDateTime(DateTime.Today);
            if (date > DateOnly.FromDateTime(DateTime.Today)) return Http.Problem("The date cannot be in the future.");
            var amount = Math.Round(req.Amount, 2);
            if (amount <= 0) return Http.Problem("Enter the amount (above zero).");
            var s = await PortalSettings.LoadAsync(db);
            var e = new PettyCashEntry
            {
                Date = date, Kind = kind, Party = Text.Cut((req.Party ?? "").Trim(), 200), Description = Text.Cut((req.Description ?? "").Trim(), 300),
                ReceiptNo = string.IsNullOrWhiteSpace(req.ReceiptNo) ? null : Text.Cut(req.ReceiptNo.Trim(), 40), VatIncluded = req.VatIncluded ?? false,
                WithholdingTax = req.WithholdingTax is > 0 ? Math.Round(req.WithholdingTax.Value, 2) : null, ById = p.UserId()
            };
            var applies = (req.Applies ?? []).Where(a => a.Amount > 0 && !string.IsNullOrWhiteSpace(a.DocNo)).ToList();
            switch (kind)
            {
                case PettyKind.Receipt:
                {
                    var no = (req.AccountNo ?? "").Trim().ToUpperInvariant();
                    var c = await db.Parties.AsNoTracking().FirstOrDefaultAsync(x => x.Kind == "C" && x.No == no);
                    if (c is null) return Http.Problem("Pick the customer who paid.");
                    if (applies.Sum(a => a.Amount) > amount + 0.004m) return Http.Problem("The invoices applied add up to more than the cash received.");
                    e.AccountType = "Customer"; e.AccountNo = no; e.Party = c.Name; e.Amount = amount; e.AppliesJson = Applied.Write(applies);
                    if (e.Description == "") e.Description = "Cash received";
                    break;
                }
                case PettyKind.Payment:
                {
                    if (e.Description == "") return Http.Problem("Describe what was paid for.");
                    if (req.AccountType == "Vendor")
                    {
                        var no = (req.AccountNo ?? "").Trim().ToUpperInvariant();
                        var v = await db.Parties.AsNoTracking().FirstOrDefaultAsync(x => x.Kind == "V" && x.No == no);
                        if (v is null) return Http.Problem("Pick the vendor.");
                        if (applies.Sum(a => a.Amount) > amount + 0.004m) return Http.Problem("The invoices applied add up to more than the payment.");
                        e.AccountType = "Vendor"; e.AccountNo = no; if (e.Party == "") e.Party = v.Name; e.AppliesJson = Applied.Write(applies);
                    }
                    else
                    {
                        var cat = string.IsNullOrWhiteSpace(req.Category) ? null : await db.ExpenseCategories.AsNoTracking().FirstOrDefaultAsync(c => c.Code == req.Category);
                        var gl = cat?.GlAccount ?? (req.AccountNo ?? "").Trim();
                        if (gl == "") return Http.Problem("Pick the expense category (or enter the G/L account).");
                        if (e.Party == "") return Http.Problem("Enter who was paid.");
                        e.AccountType = "G/L Account"; e.AccountNo = gl; e.ExpenseCategory = cat?.Code;
                    }
                    if (amount > await BalanceAsync(db, null)) return Http.Problem("There is not enough cash in the petty cash book for this payment. Record the top-up first.");
                    e.Amount = -amount;
                    break;
                }
                case PettyKind.TopUp:
                    e.AccountType = "Bank Account"; e.Amount = amount; if (e.Description == "") e.Description = "Top-up from bank"; if (e.Party == "") e.Party = "Bank";
                    break;
                case PettyKind.Banking:
                    if (amount > await BalanceAsync(db, null)) return Http.Problem("The amount banked is more than the cash in the book.");
                    e.AccountType = "Bank Account"; e.Amount = -amount; if (e.Description == "") e.Description = "Cash banked"; if (e.Party == "") e.Party = "Bank";
                    break;
            }
            e.No = await NextNoAsync(db, date);
            db.PettyCash.Add(e);
            Audit.Log(db, p.UserId(), "PettyCash", nameof(PettyCashEntry), e.No, $"{kind} {e.Amount:N2} {e.Party} {e.AccountType} {e.AccountNo} {e.Description}");
            await db.SaveChangesAsync();
            return Results.Ok(new { e.Id, e.No, balance = await BalanceAsync(db, null), warnLow = s.PettyCashFloat > 0 && await BalanceAsync(db, null) < s.PettyCashFloat * 0.25m });
        }).RequireAuthorization(Policies.Preparer);

        g.MapPost("/{id:int}/attachment", async (int id, HttpRequest req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var e = await db.PettyCash.FindAsync(id);
            if (e is null) return Http.NotFound();
            if (!req.HasFormContentType) return Http.Problem("Send the file as a form upload.");
            var file = (await req.ReadFormAsync()).Files.GetFile("file");
            if (file is null || file.Length == 0) return Http.Problem("Choose the photo or PDF of the receipt.");
            if (file.Length > MaxAttachment) return Http.Problem("The file is larger than 5 MB.");
            var type = file.ContentType ?? "application/octet-stream";
            if (!(type.StartsWith("image/", StringComparison.Ordinal) || type == "application/pdf")) return Http.Problem("Attach a photo (JPG/PNG) or a PDF.");
            using var ms = new MemoryStream(); await file.CopyToAsync(ms);
            e.Attachment = ms.ToArray(); e.AttachmentName = Text.Cut(file.FileName, 200); e.AttachmentType = type;
            Audit.Log(db, p.UserId(), "PettyAttachment", nameof(PettyCashEntry), e.No, e.AttachmentName);
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(Policies.Preparer).DisableAntiforgery();

        g.MapGet("/{id:int}/attachment", async (int id, ReconDbContext db) =>
        {
            var e = await db.PettyCash.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            return e?.Attachment is null ? Http.NotFound("No attachment.") : Results.File(e.Attachment, e.AttachmentType ?? "application/octet-stream", e.AttachmentName ?? $"{e.No}");
        });

        g.MapPost("/{id:int}/void", async (int id, ReasonBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var e = await db.PettyCash.FindAsync(id);
            if (e is null) return Http.NotFound();
            if (e.Voided) return Http.Conflict("Already voided.");
            if (e.ExportId is not null) return Http.Conflict("This entry was exported to BC. Cancel that export first, or record a correcting entry.");
            if (string.IsNullOrWhiteSpace(req.Reason)) return Http.Problem("Give the reason.");
            e.Voided = true; e.VoidReason = Text.Cut(req.Reason.Trim(), 300);
            Audit.Log(db, p.UserId(), "PettyVoid", nameof(PettyCashEntry), e.No, e.VoidReason);
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(Policies.Preparer);

        // Cash count: compares the box with the book; a difference is posted to the count difference G/L account.
        g.MapPost("/count", async (CountBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var date = req.Date ?? DateOnly.FromDateTime(DateTime.Today);
            if (req.Counted < 0) return Http.Problem("The counted amount cannot be negative.");
            var book = await BalanceAsync(db, date);
            var diff = Math.Round(req.Counted - book, 2);
            var s = await PortalSettings.LoadAsync(db);
            if (diff != 0 && string.IsNullOrWhiteSpace(req.Reason)) return Http.Problem($"The count differs from the book by {diff:N2}. Give the reason.");
            if (diff != 0 && string.IsNullOrEmpty(s.CountDifferenceGl)) return Http.Problem("Set the count difference G/L account in Administration → Settings first.");
            var c = new CashCount
            {
                Date = date, BookBalance = book, Counted = Math.Round(req.Counted, 2), Reason = string.IsNullOrWhiteSpace(req.Reason) ? null : Text.Cut(req.Reason.Trim(), 500),
                DenominationsJson = req.Denominations is { Count: > 0 } ? JsonSerializer.Serialize(req.Denominations) : null, ById = p.UserId()
            };
            db.CashCounts.Add(c);
            if (diff != 0)
            {
                db.PettyCash.Add(new PettyCashEntry
                {
                    No = await NextNoAsync(db, date), Date = date, Kind = PettyKind.CountAdjustment, Amount = diff, Party = "Cash count",
                    AccountType = "G/L Account", AccountNo = s.CountDifferenceGl, Description = Text.Cut($"Cash count {(diff > 0 ? "over" : "short")}: {c.Reason}", 300), ById = p.UserId()
                });
            }
            Audit.Log(db, p.UserId(), "CashCount", nameof(CashCount), date.ToString("yyyy-MM-dd"), $"book {book:N2}, counted {c.Counted:N2}, difference {diff:N2}");
            await db.SaveChangesAsync();
            return Results.Ok(new { book, counted = c.Counted, difference = diff });
        }).RequireAuthorization(Policies.Preparer);

        g.MapGet("/counts", async (ReconDbContext db) =>
        {
            var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.FullName);
            var list = await db.CashCounts.AsNoTracking().OrderByDescending(c => c.Date).ThenByDescending(c => c.Id).Take(100).ToListAsync();
            return Results.Ok(list.Select(c => new { c.Id, c.Date, c.BookBalance, c.Counted, difference = c.Counted - c.BookBalance, c.Reason, c.DenominationsJson, by = users.GetValueOrDefault(c.ById), c.At }));
        });
    }

    /// <summary>PC-yymmdd-NN, numbered per day.</summary>
    private static async Task<string> NextNoAsync(ReconDbContext db, DateOnly date)
    {
        var prefix = $"PC-{date:yyMMdd}-";
        var pending = db.ChangeTracker.Entries<PettyCashEntry>().Count(x => x.State == EntityState.Added && x.Entity.No.StartsWith(prefix));
        var n = await db.PettyCash.CountAsync(e => e.No.StartsWith(prefix)) + pending + 1;
        return $"{prefix}{n:00}";
    }
}
