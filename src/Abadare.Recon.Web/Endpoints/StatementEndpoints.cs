using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Abadare.Recon.Core.Ledger;
using Abadare.Recon.Core.Statements;
using Abadare.Recon.Web.Auth;
using Abadare.Recon.Web.Data;
using Abadare.Recon.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Abadare.Recon.Web.Endpoints;

/// <summary>Bank statement uploads (CSV) and BC open ledger entry uploads (Customer / Vendor Ledger Entries).</summary>
public static class StatementEndpoints
{
    public const long MaxStatementBytes = 20 * 1024 * 1024;

    private static readonly Dictionary<string, BankLayout> LayoutOf = new()
    {
        ["KCB"] = BankLayout.Kcb, ["COOP"] = BankLayout.Coop, ["IM"] = BankLayout.IAndM, ["EQUITY"] = BankLayout.Equity
    };

    public static void MapStatementEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/statements").RequireAuthorization(Policies.Ready);

        // The accountant uploads a bank CSV for one account. confirm=false only previews.
        g.MapPost("/upload", async (HttpRequest req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            if (!req.HasFormContentType) return Http.Problem("Send the file as a form upload.");
            var form = await req.ReadFormAsync();
            var file = form.Files.GetFile("file");
            var acctId = form["accountId"].ToString();
            var confirm = form["confirm"].ToString() == "true";
            if (file is null || file.Length == 0) return Http.Problem("Choose a CSV file.");
            if (file.Length > MaxStatementBytes) return Http.Problem("The file is larger than 20 MB.");
            var acct = await db.BankAccounts.FindAsync(acctId);
            if (acct is null) return Http.Problem("Pick the bank account.");

            string text;
            using (var sr = new StreamReader(file.OpenReadStream(), Encoding.UTF8, true)) text = await sr.ReadToEndAsync();
            var layout = StatementParser.Detect(text);
            if (layout == BankLayout.Unknown) return Http.Problem($"{file.FileName}: layout not recognised. Expected the bank's CSV download (Co-op: Posting Date, …, Narration …).");
            if (!LayoutOf.TryGetValue(acct.Bank, out var expected) || expected != layout)
                return Http.Problem($"{file.FileName} looks like a {layout} statement but {acct.Name} is a {acct.Bank} account. Pick the matching account.");

            ParseResult parsed;
            try { parsed = StatementParser.Parse(text, layout); }
            catch (FormatException ex) { return Http.Problem(ex.Message); }
            if (parsed.Lines.Count == 0) return Http.Problem("No transactions found in the file.");

            var existing = (await db.StatementLines.Where(l => l.BankAccountId == acct.Id && l.TxnDate >= parsed.From && l.TxnDate <= parsed.To)
                .Select(l => l.DedupKey).ToListAsync()).ToHashSet();
            // The same transaction can appear twice in one file only if the bank printed it twice; keep both by suffixing.
            var seenInFile = new Dictionary<string, int>();
            var keyed = parsed.Lines.Select(l =>
            {
                var k = l.DedupKey; var n = seenInFile.GetValueOrDefault(k); seenInFile[k] = n + 1;
                return (Line: l, Key: n == 0 ? k : $"{k}#{n}");
            }).ToList();
            var fresh = keyed.Where(x => !existing.Contains(x.Key)).ToList();

            var summary = new
            {
                file = file.FileName, account = acct.Name, layout = layout.ToString(),
                from = parsed.From, to = parsed.To, lines = parsed.Lines.Count, newLines = fresh.Count, skipped = parsed.Lines.Count - fresh.Count,
                receipts = fresh.Count(x => x.Line.MoneyIn > 0), payments = fresh.Count(x => x.Line.MoneyOut > 0),
                reversals = fresh.Count(x => x.Line.Class is LineClass.Reversal or LineClass.Reversed),
                moneyIn = fresh.Sum(x => x.Line.MoneyIn), moneyOut = fresh.Sum(x => x.Line.MoneyOut)
            };
            if (!confirm || fresh.Count == 0) return Results.Ok(new { preview = true, summary });

            var me = await CurrentUser.GetAsync(p, db);
            if (me is null || me.Role != UserRole.Accountant) return Http.Forbidden("Only the accountant uploads bank statements.");
            var upload = new StatementUpload
            {
                FileName = Text.Cut(file.FileName, 200), BankAccountId = acct.Id, Layout = layout.ToString(), UploadedById = me.Id,
                FromDate = parsed.From, ToDate = parsed.To, LinesInFile = parsed.Lines.Count, LinesAdded = fresh.Count,
                Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
            };
            db.StatementUploads.Add(upload);
            await db.SaveChangesAsync();
            var entities = fresh.Select(x => new StatementLine
            {
                UploadId = upload.Id, BankAccountId = acct.Id, TxnDate = x.Line.Date, ValueDate = x.Line.ValueDate,
                Details = Text.Cut(x.Line.Details, 500), MoneyIn = x.Line.MoneyIn, MoneyOut = x.Line.MoneyOut, BankRef = Text.Cut(x.Line.BankRef, 200),
                DocNo = Text.Cut(x.Line.DocNo, 200), Ref = x.Line.Ref == "" ? null : Text.Cut(x.Line.Ref, 200), Channel = x.Line.Channel,
                Phone = x.Line.Phone == "" ? null : x.Line.Phone, Payer = Text.Cut(x.Line.Payer, 200), Class = x.Line.Class.ToString(), DedupKey = Text.Cut(x.Key, 450)
            }).ToList();
            db.StatementLines.AddRange(entities);
            await db.SaveChangesAsync();
            // Link reversal pairs that arrived in this file.
            var byIndex = fresh.Select((x, i) => (x.Line.Index, Entity: entities[i])).ToDictionary(t => t.Index, t => t.Entity);
            foreach (var (line, ent) in fresh.Select((x, i) => (x.Line, entities[i])))
                if (line.PairedIndex is int pi && byIndex.TryGetValue(pi, out var other)) ent.PairedLineId = other.Id;
            Audit.Log(db, me.Id, "UploadStatement", nameof(StatementUpload), upload.Id.ToString(), $"{file.FileName}: {fresh.Count} new lines, {acct.Name}");
            await db.SaveChangesAsync();
            return Results.Ok(new { preview = false, uploadId = upload.Id, summary });
        }).DisableAntiforgery();

        g.MapGet("/uploads", async (ReconDbContext db) =>
        {
            var ups = await db.StatementUploads.AsNoTracking().OrderByDescending(u => u.UploadedAt).Take(300).ToListAsync();
            var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.FullName);
            return Results.Ok(ups.Select(u => new { u.Id, u.FileName, u.BankAccountId, u.Layout, u.UploadedAt, by = users.GetValueOrDefault(u.UploadedById), u.FromDate, u.ToDate, u.LinesInFile, u.LinesAdded }));
        });

        // ---------- BC open ledger entries ----------
        var lg = app.MapGroup("/api/ledger").RequireAuthorization(Policies.Ready);

        // Replaces the open entries of that kind with the file's open entries (the latest export is the current picture).
        lg.MapPost("/upload", async (HttpRequest req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            if (!req.HasFormContentType) return Http.Problem("Send the file as a form upload.");
            var form = await req.ReadFormAsync();
            var file = form.Files.GetFile("file");
            var kind = form["kind"].ToString() == "V" ? LedgerKind.Vendor : LedgerKind.Customer;
            var confirm = form["confirm"].ToString() == "true";
            if (file is null || file.Length == 0) return Http.Problem("Choose the exported ledger entries (Excel or CSV).");
            if (file.Length > MaxStatementBytes) return Http.Problem("The file is larger than 20 MB.");
            using var ms = new MemoryStream(); await file.CopyToAsync(ms);
            var bytes = ms.ToArray();
            LedgerImportResult parsed;
            try { parsed = LedgerImport.Parse(SheetReader.Read(bytes, file.FileName), kind); }
            catch (Exception ex) { return Http.Problem($"{file.FileName}: {ex.Message}"); }
            var k = kind == LedgerKind.Customer ? "C" : "V";
            var summary = new
            {
                file = file.FileName, kind = kind.ToString(), open = parsed.Rows.Count, skippedClosed = parsed.SkippedClosed,
                parties = parsed.Rows.Select(r => r.PartyNo).Distinct().Count(), remaining = parsed.Rows.Sum(r => r.RemainingAmount),
                currencies = parsed.Rows.Select(r => r.CurrencyCode == "" ? "KES" : r.CurrencyCode).Distinct(), warnings = parsed.Warnings.Take(20)
            };
            if (!confirm) return Results.Ok(new { preview = true, summary });

            var me = await CurrentUser.GetAsync(p, db);
            if (me is null || me.Role != UserRole.Accountant) return Http.Forbidden("Only the accountant uploads ledger entries.");
            var up = new LedgerUpload
            {
                Kind = k, FileName = Text.Cut(file.FileName, 200), UploadedById = me.Id, Rows = parsed.Rows.Count, Total = parsed.Rows.Sum(r => r.RemainingAmount),
                Sha256 = Convert.ToHexString(SHA256.HashData(bytes))
            };
            await using var tx = await db.Database.BeginTransactionAsync();
            db.LedgerUploads.Add(up);
            await db.SaveChangesAsync();
            await db.OpenEntries.Where(e => e.Kind == k).ExecuteDeleteAsync();
            db.OpenEntries.AddRange(parsed.Rows.Select(r => new OpenEntry
            {
                UploadId = up.Id, Kind = k, EntryNo = r.EntryNo, PartyNo = Text.Cut(r.PartyNo.ToUpperInvariant(), 20), PostingDate = r.PostingDate, DueDate = r.DueDate,
                DocType = Text.Cut(r.DocumentType, 30), DocNo = Text.Cut(r.DocumentNo, 40), ExternalDocNo = r.ExternalDocumentNo is null ? null : Text.Cut(r.ExternalDocumentNo, 40),
                Description = r.Description is null ? null : Text.Cut(r.Description, 200), Currency = r.CurrencyCode, Amount = r.Amount, Remaining = r.RemainingAmount
            }));
            // Customers / vendors named in the file are added (or renamed) in the party list.
            var parties = await db.Parties.Where(x => x.Kind == k).ToDictionaryAsync(x => x.No);
            foreach (var grp in parsed.Rows.Where(r => r.PartyName != "").GroupBy(r => r.PartyNo.ToUpperInvariant()))
            {
                var name = Text.Cut(grp.First().PartyName, 200);
                if (parties.TryGetValue(grp.Key, out var x)) { if (x.Name != name) { x.Name = name; x.UpdatedAt = DateTimeOffset.UtcNow; } }
                else db.Parties.Add(parties[grp.Key] = new Party { Kind = k, No = Text.Cut(grp.Key, 20), Name = name });
            }
            Audit.Log(db, me.Id, "UploadLedger", nameof(LedgerUpload), up.Id.ToString(), $"{file.FileName}: {parsed.Rows.Count} open {kind} entries");
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Results.Ok(new { preview = false, summary });
        }).DisableAntiforgery();

        lg.MapGet("/uploads", async (ReconDbContext db) =>
        {
            var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.FullName);
            var ups = await db.LedgerUploads.AsNoTracking().OrderByDescending(u => u.Id).Take(100).ToListAsync();
            return Results.Ok(ups.Select(u => new { u.Id, u.Kind, u.FileName, u.UploadedAt, by = users.GetValueOrDefault(u.UploadedById), u.Rows, u.Total }));
        });

        // Open entries of one customer or vendor, less what the portal has already applied (not yet in BC).
        lg.MapGet("/open", async (ReconDbContext db, string? kind, string? party) =>
        {
            var k = kind == "V" ? "V" : "C";
            var q = db.OpenEntries.AsNoTracking().Where(e => e.Kind == k);
            if (!string.IsNullOrWhiteSpace(party)) { var pn = party.Trim().ToUpperInvariant(); q = q.Where(e => e.PartyNo == pn); }
            var list = await q.OrderBy(e => e.PartyNo).ThenBy(e => e.DueDate ?? e.PostingDate).Take(3000).ToListAsync();
            var used = await AppliedSoFar(db, k);
            return Results.Ok(list.Select(e => new
            {
                e.Id, e.PartyNo, e.PostingDate, e.DueDate, e.DocType, e.DocNo, e.ExternalDocNo, e.Description, e.Currency, e.Amount, e.Remaining,
                applied = used.GetValueOrDefault(e.DocNo), left = Left(e.Remaining, used.GetValueOrDefault(e.DocNo))
            }));
        });
    }

    /// <summary>What the portal has applied to each document since the last ledger upload of that kind (allocations and petty cash).</summary>
    public static async Task<Dictionary<string, decimal>> AppliedSoFar(ReconDbContext db, string kind)
    {
        var since = (await db.LedgerUploads.AsNoTracking().Where(u => u.Kind == kind).OrderByDescending(u => u.Id).FirstOrDefaultAsync())?.UploadedAt;
        var akind = kind == "V" ? AllocKind.Vendor : AllocKind.Customer;
        var allocs = await db.Allocations.AsNoTracking().Where(a => a.Kind == akind && a.AppliesJson != null).Select(a => new { a.At, a.AppliesJson }).ToListAsync();
        var pettyType = kind == "V" ? "Vendor" : "Customer";
        var petty = await db.PettyCash.AsNoTracking().Where(e => !e.Voided && e.AccountType == pettyType && e.AppliesJson != null).Select(e => new { e.At, e.AppliesJson }).ToListAsync();
        var result = new Dictionary<string, decimal>();
        foreach (var x in allocs.Select(a => (a.At, a.AppliesJson)).Concat(petty.Select(e => (e.At, e.AppliesJson))))
        {
            if (since is { } s && x.At < s) continue;
            foreach (var d in Applied.Read(x.AppliesJson)) result[d.DocNo] = result.GetValueOrDefault(d.DocNo) + d.Amount;
        }
        return result;
    }

    /// <summary>Remaining after the portal's applications (vendor invoices are negative in BC).</summary>
    public static decimal Left(decimal remaining, decimal applied) => remaining < 0 ? Math.Min(0, remaining + applied) : Math.Max(0, remaining - applied);
}
