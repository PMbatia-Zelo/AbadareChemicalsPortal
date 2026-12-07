using System.Security.Claims;
using Abadare.Recon.Core.Ledger;
using Abadare.Recon.Core.Security;
using Abadare.Recon.Web.Auth;
using Abadare.Recon.Web.Data;
using Abadare.Recon.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Abadare.Recon.Web.Endpoints;

public sealed record IssuePinRequest(string? Phone);
public sealed record UserBody(string? FullName, string? Role, string? BatchName, string? Email, bool? Active);
public sealed record AccountBody(string? Id, string? Bank, string? Number, string? Name, string? Currency, string? Purpose, string? Paybill, string? BcBankCode, bool? Active);
public sealed record CategoryBody(string? Code, string? Name, string? GlAccount, bool? Active, int? SortOrder);
public sealed record PartyBody(string? Kind, string? No, string? Name, string? Phone, bool? Blocked);

/// <summary>
/// Administration (System Admin): users and PINs, bank accounts, petty cash expense categories, settings, customers /
/// vendors. Abadare has no approval workflow, so changes apply directly; every change is in the audit log.
/// The System Admin does not transact (no uploads, allocations or exports).
/// </summary>
public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin");

        g.MapGet("/users", async (ReconDbContext db) =>
        {
            var users = await db.Users.AsNoTracking().OrderBy(u => u.FullName).ToListAsync();
            return Results.Ok(users.Select(u => new
            {
                u.Id, u.FullName, u.BatchName, phone = u.Phone is null ? null : PhoneNumber.Mask(u.Phone), role = u.Role.ToString(),
                hasPin = u.PinHash != null, u.Email, locked = u.LockedUntil > DateTimeOffset.UtcNow, u.MustChangePin, u.IsActive
            }));
        }).RequireAuthorization(Policies.Admin);

        g.MapPost("/users", async (UserBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            if (string.IsNullOrWhiteSpace(req.FullName)) return Http.Problem("Enter the user's name.");
            if (!Enum.TryParse<UserRole>(req.Role, out var role)) return Http.Problem("Choose a role.");
            var u = new AppUser { FullName = req.FullName.Trim(), Role = role, BatchName = Clean(req.BatchName, 10)?.ToUpperInvariant(), Email = Clean(req.Email, 200) };
            db.Users.Add(u);
            await db.SaveChangesAsync();
            Audit.Log(db, p.UserId(), "CreateUser", nameof(AppUser), u.Id.ToString(), $"{u.FullName} ({u.Role})");
            await db.SaveChangesAsync();
            return Results.Ok(new { u.Id });
        }).RequireAuthorization(Policies.Admin);

        g.MapPut("/users/{id:int}", async (int id, UserBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var u = await db.Users.FindAsync(id);
            if (u is null) return Http.NotFound("User not found.");
            if (!string.IsNullOrWhiteSpace(req.FullName)) u.FullName = req.FullName.Trim();
            if (req.Role is not null)
            {
                if (!Enum.TryParse<UserRole>(req.Role, out var role)) return Http.Problem("Choose a role.");
                if (u.Id == p.UserId() && role != u.Role) return Http.Forbidden("You cannot change your own role.");
                u.Role = role;
            }
            u.BatchName = Clean(req.BatchName, 10)?.ToUpperInvariant();
            u.Email = Clean(req.Email, 200);
            if (req.Active is bool active && active != u.IsActive)
            {
                if (u.Id == p.UserId()) return Http.Forbidden("You cannot deactivate yourself.");
                u.IsActive = active;
                if (!active) { u.Phone = null; u.PinHash = null; u.MustChangePin = true; }
            }
            Audit.Log(db, p.UserId(), "UpdateUser", nameof(AppUser), u.Id.ToString(), $"{u.FullName} ({u.Role}) batch {u.BatchName} {(u.IsActive ? "active" : "inactive")}");
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(Policies.Admin);

        // Issue a temporary PIN (shown once) and optionally set the phone. Unlocks the account and signs out old sessions.
        g.MapPost("/users/{id:int}/pin", async (int id, IssuePinRequest req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var u = await db.Users.FindAsync(id);
            if (u is null) return Http.NotFound("User not found.");
            if (u.Id == p.UserId()) return Http.Forbidden("Ask another System Admin to reset your own PIN.");
            if (!u.IsActive) return Http.Problem("Activate the user first.");
            if (!string.IsNullOrWhiteSpace(req.Phone))
            {
                var phone = PhoneNumber.Normalize(req.Phone);
                if (phone is null) return Http.Problem("Enter a Kenyan mobile number, e.g. 0712 345 678.");
                if (await db.Users.AnyAsync(x => x.Phone == phone && x.Id != id)) return Http.Conflict("That phone number belongs to another user.");
                u.Phone = phone;
            }
            if (u.Phone is null) return Http.Problem("Set the user's phone number.");
            var pin = PinHasher.GenerateTemporaryPin();
            u.PinHash = PinHasher.Hash(pin); u.MustChangePin = true; u.FailedPinAttempts = 0; u.LockedUntil = null;
            Audit.Log(db, p.UserId(), "IssuePin", nameof(AppUser), u.Id.ToString(), $"{u.FullName} {PhoneNumber.Mask(u.Phone)}");
            await db.SaveChangesAsync();
            return Results.Ok(new { pin, phone = PhoneNumber.Mask(u.Phone) });
        }).RequireAuthorization(Policies.Admin);

        // ---------- bank accounts ----------
        g.MapPost("/accounts", async (AccountBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var id = Clean(req.Id, 40)?.ToUpperInvariant();
            if (id is null) return Http.Problem("Enter a short code for the account, e.g. COOP-COLL.");
            if (string.IsNullOrWhiteSpace(req.Name)) return Http.Problem("Enter the account name.");
            if (string.IsNullOrWhiteSpace(req.BcBankCode)) return Http.Problem("Enter the BC bank account no. used on the journals.");
            var purpose = (req.Purpose ?? "RECEIPTS").ToUpperInvariant();
            if (purpose is not ("RECEIPTS" or "PAYMENTS" or "BOTH")) return Http.Problem("Purpose is RECEIPTS, PAYMENTS or BOTH.");
            var bank = (req.Bank ?? "COOP").ToUpperInvariant();
            if (bank is not ("COOP" or "KCB" or "IM" or "EQUITY")) return Http.Problem("Bank statement layout is COOP, KCB, IM or EQUITY.");
            var a = await db.BankAccounts.FindAsync(id);
            var isNew = a is null;
            a ??= new BankAccount { Id = id };
            a.Bank = bank; a.Number = (req.Number ?? "").Trim(); a.Name = req.Name.Trim(); a.Purpose = purpose;
            a.Currency = (req.Currency ?? "").Trim().ToUpperInvariant() is "KES" ? "" : (req.Currency ?? "").Trim().ToUpperInvariant();
            a.Paybill = Clean(req.Paybill, 20); a.BcBankCode = req.BcBankCode.Trim().ToUpperInvariant(); a.IsActive = req.Active ?? true;
            if (isNew) db.BankAccounts.Add(a);
            Audit.Log(db, p.UserId(), isNew ? "CreateAccount" : "UpdateAccount", nameof(BankAccount), a.Id, $"{a.Name} {a.Currency} {a.Purpose} → {a.BcBankCode}");
            await db.SaveChangesAsync();
            return Results.Ok(new { a.Id });
        }).RequireAuthorization(Policies.Admin);

        // ---------- petty cash expense categories ----------
        g.MapPost("/categories", async (CategoryBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var code = Clean(req.Code, 20)?.ToUpperInvariant();
            if (code is null || string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.GlAccount)) return Http.Problem("Enter the code, name and G/L account.");
            var c = await db.ExpenseCategories.FindAsync(code);
            var isNew = c is null;
            c ??= new ExpenseCategory { Code = code };
            c.Name = req.Name.Trim(); c.GlAccount = req.GlAccount.Trim(); c.IsActive = req.Active ?? true; c.SortOrder = req.SortOrder ?? c.SortOrder;
            if (isNew) db.ExpenseCategories.Add(c);
            Audit.Log(db, p.UserId(), isNew ? "CreateCategory" : "UpdateCategory", nameof(ExpenseCategory), c.Code, $"{c.Name} → {c.GlAccount}");
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(Policies.Admin);

        // ---------- settings ----------
        g.MapPut("/settings", async (Dictionary<string, string?> req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            foreach (var (k, v) in req)
            {
                if (!PortalSettings.Keys.Contains(k)) return Http.Problem($"Unknown setting {k}.");
                var s = await db.Settings.FindAsync(k);
                var value = Text.Cut((v ?? "").Trim(), 1000);
                if (s is null) db.Settings.Add(new Setting { Key = k, Value = value }); else s.Value = value;
            }
            Audit.Log(db, p.UserId(), "UpdateSettings", nameof(Setting), null, string.Join("; ", req.Select(kv => $"{kv.Key}={kv.Value}")));
            await db.SaveChangesAsync();
            return Results.Ok(await PortalSettings.LoadAsync(db));
        }).RequireAuthorization(Policies.Admin);

        // ---------- customers / vendors (single edit, e.g. a payer phone; bulk comes from the ledger uploads) ----------
        g.MapPost("/parties", async (PartyBody req, ClaimsPrincipal p, ReconDbContext db) =>
        {
            var kind = req.Kind is "V" ? "V" : "C";
            var no = Clean(req.No, 20)?.ToUpperInvariant();
            if (no is null || string.IsNullOrWhiteSpace(req.Name)) return Http.Problem("Enter the number and name.");
            var x = await db.Parties.FindAsync(kind, no);
            var isNew = x is null;
            x ??= new Party { Kind = kind, No = no };
            x.Name = req.Name.Trim(); x.Phone = Clean(req.Phone, 20); x.Blocked = req.Blocked ?? false; x.UpdatedAt = DateTimeOffset.UtcNow;
            if (isNew) db.Parties.Add(x);
            Audit.Log(db, p.UserId(), isNew ? "CreateParty" : "UpdateParty", nameof(Party), $"{kind}:{no}", x.Name);
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(Policies.Admin);

        // Customer or vendor list from BC (Customers / Vendors page, Open in Excel): No., Name, Phone No.
        g.MapPost("/parties/upload", async (HttpRequest http, ClaimsPrincipal p, ReconDbContext db) =>
        {
            if (!http.HasFormContentType) return Http.Problem("Send the file as a form upload.");
            var form = await http.ReadFormAsync();
            var file = form.Files.GetFile("file");
            var kind = form["kind"].ToString() == "V" ? "V" : "C";
            if (file is null || file.Length == 0) return Http.Problem("Choose the exported list.");
            using var ms = new MemoryStream(); await file.CopyToAsync(ms);
            List<string[]> rows;
            try { rows = SheetReader.Read(ms.ToArray(), file.FileName); } catch (Exception ex) { return Http.Problem($"{file.FileName} could not be read: {ex.Message}"); }
            var hi = rows.FindIndex(r => r.Any(c => Norm(c) == "no") && r.Any(c => Norm(c) == "name"));
            if (hi < 0) return Http.Problem("No heading row with 'No.' and 'Name' was found.");
            var head = rows[hi].Select(Norm).ToArray();
            int cNo = Array.IndexOf(head, "no"), cName = Array.IndexOf(head, "name"), cPhone = Array.FindIndex(head, h => h is "phoneno" or "mobilephoneno" or "phone");
            var existing = await db.Parties.Where(x => x.Kind == kind).ToDictionaryAsync(x => x.No);
            int added = 0, updated = 0;
            foreach (var r in rows.Skip(hi + 1))
            {
                string Get(int i) => i >= 0 && i < r.Length ? r[i].Trim() : "";
                var no = Get(cNo).ToUpperInvariant(); if (no == "") continue;
                var name = Text.Cut(Get(cName), 200); var phone = Text.Cut(Get(cPhone), 20);
                if (existing.TryGetValue(no, out var x)) { x.Name = name; if (phone != "") x.Phone = phone; x.UpdatedAt = DateTimeOffset.UtcNow; updated++; }
                else { db.Parties.Add(existing[no] = new Party { Kind = kind, No = Text.Cut(no, 20), Name = name, Phone = phone == "" ? null : phone }); added++; }
            }
            Audit.Log(db, p.UserId(), "UploadParties", nameof(Party), kind, $"{file.FileName}: {added} added, {updated} updated");
            await db.SaveChangesAsync();
            return Results.Ok(new { added, updated });
        }).RequireAuthorization(Policies.Ready).DisableAntiforgery().AddEndpointFilter(async (ctx, next) =>
        {
            var role = ctx.HttpContext.User.FindFirstValue(ClaimTypes.Role);
            return role is nameof(UserRole.SystemAdmin) or nameof(UserRole.Accountant) ? await next(ctx) : Http.Forbidden("Only the accountant or the System Admin can upload customer and vendor lists.");
        });

        g.MapGet("/audit", async (ReconDbContext db, string? entity, int? user, DateOnly? from, DateOnly? to) =>
        {
            var q = db.AuditLogs.AsNoTracking();
            if (!string.IsNullOrEmpty(entity)) q = q.Where(a => a.Entity == entity);
            if (user is not null) q = q.Where(a => a.UserId == user);
            var list = await q.OrderByDescending(a => a.Id).Take(3000).ToListAsync();
            if (from is { } f) list = list.Where(a => DateOnly.FromDateTime(a.At.LocalDateTime) >= f).ToList();
            if (to is { } t) list = list.Where(a => DateOnly.FromDateTime(a.At.LocalDateTime) <= t).ToList();
            var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.FullName);
            return Results.Ok(list.Take(1000).Select(a => new { a.At, by = a.UserId is int i ? users.GetValueOrDefault(i) : "system", a.Action, a.Entity, a.EntityId, a.Detail }));
        }).RequireAuthorization(Policies.AdminOrAuditor);
    }

    private static string? Clean(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : Text.Cut(s.Trim(), max);
    private static string Norm(string s) => new string((s ?? "").ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
}
