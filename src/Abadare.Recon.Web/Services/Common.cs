using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Abadare.Recon.Web.Auth;
using Abadare.Recon.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Abadare.Recon.Web.Services;

public static class Http
{
    public static IResult Problem(string message, int status = StatusCodes.Status400BadRequest) =>
        Results.Json(new { error = message }, statusCode: status);
    public static IResult Forbidden(string message) => Problem(message, StatusCodes.Status403Forbidden);
    public static IResult NotFound(string what = "Not found.") => Problem(what, StatusCodes.Status404NotFound);
    public static IResult Conflict(string message) => Problem(message, StatusCodes.Status409Conflict);
}

public static class Audit
{
    public static void Log(ReconDbContext db, int? userId, string action, string entity, string? id, string? detail = null) =>
        db.AuditLogs.Add(new AuditLog { UserId = userId, Action = action, Entity = entity, EntityId = id, Detail = detail is { Length: > 2000 } ? detail[..2000] : detail });
}

public static class CurrentUser
{
    public static async Task<AppUser?> GetAsync(ClaimsPrincipal p, ReconDbContext db) =>
        await db.Users.FirstOrDefaultAsync(u => u.Id == p.UserId());
}

/// <summary>Per-company configuration kept in the Settings table (Administration → Settings), with defaults.</summary>
public sealed class PortalSettings
{
    public string CompanyName { get; init; } = "Abadare Chemicals";
    public string CashReceiptTemplate { get; init; } = "CASHRCPT";
    public string PaymentTemplate { get; init; } = "PAYMENT";
    public string GeneralTemplate { get; init; } = "GENERAL";
    public string DefaultBatch { get; init; } = "PORTAL";
    /// <summary>"Bank Account" or "G/L Account": how petty cash is set up in BC.</summary>
    public string PettyCashAccountType { get; init; } = "G/L Account";
    public string PettyCashAccountNo { get; init; } = "";
    public decimal PettyCashFloat { get; init; } = 50000m;
    /// <summary>G/L account for cash count differences (over / short).</summary>
    public string CountDifferenceGl { get; init; } = "";
    public string Dim1 { get; init; } = "";
    public string Dim2 { get; init; } = "";
    /// <summary>Remind this many days before a post-dated cheque's date.</summary>
    public int PdcReminderDays { get; init; } = 1;

    public static readonly string[] Keys = ["CompanyName", "CashReceiptTemplate", "PaymentTemplate", "GeneralTemplate", "DefaultBatch",
        "PettyCashAccountType", "PettyCashAccountNo", "PettyCashFloat", "CountDifferenceGl", "Dim1", "Dim2", "PdcReminderDays"];

    public static async Task<PortalSettings> LoadAsync(ReconDbContext db)
    {
        var d = await db.Settings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value);
        string S(string k, string def) => d.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : def;
        return new PortalSettings
        {
            CompanyName = S("CompanyName", "Abadare Chemicals"), CashReceiptTemplate = S("CashReceiptTemplate", "CASHRCPT"),
            PaymentTemplate = S("PaymentTemplate", "PAYMENT"), GeneralTemplate = S("GeneralTemplate", "GENERAL"), DefaultBatch = S("DefaultBatch", "PORTAL"),
            PettyCashAccountType = S("PettyCashAccountType", "G/L Account") == "Bank Account" ? "Bank Account" : "G/L Account",
            PettyCashAccountNo = S("PettyCashAccountNo", ""),
            PettyCashFloat = decimal.TryParse(S("PettyCashFloat", "50000"), NumberStyles.Number, CultureInfo.InvariantCulture, out var f) ? f : 50000m,
            CountDifferenceGl = S("CountDifferenceGl", ""), Dim1 = S("Dim1", ""), Dim2 = S("Dim2", ""),
            PdcReminderDays = int.TryParse(S("PdcReminderDays", "1"), out var r) ? Math.Clamp(r, 0, 30) : 1
        };
    }

    public string BatchFor(AppUser u) => string.IsNullOrWhiteSpace(u.BatchName) ? DefaultBatch : u.BatchName!.Trim().ToUpperInvariant();
}

/// <summary>Product version shown in the footer and at /api/version (see docs/VERSIONING.md).</summary>
public static class AppVersion
{
    public const string Product = "Abadare Recon Portal";
    private static readonly Assembly Asm = typeof(AppVersion).Assembly;
    public static string Informational => Asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
    public static string Version => Informational.Split('+')[0];
    public static string Commit => Informational.Contains('+') ? Informational.Split('+')[1] : "dev";
    public static string? BuiltAt => Asm.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BuildDate")?.Value;

    public static object Describe(IWebHostEnvironment env)
    {
        var rel = Path.Combine(AppContext.BaseDirectory, "release.json");
        JsonElement? release = null;
        if (File.Exists(rel)) { try { release = JsonDocument.Parse(File.ReadAllText(rel)).RootElement; } catch (JsonException) { } }
        var environment = release?.TryGetProperty("environment", out var e) == true ? e.GetString() : env.IsDevelopment() ? "dev" : "live";
        DateTime? built = DateTime.TryParse(BuiltAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var b) ? b : null;
        var label = $"{Product} v{Version} · {(Commit.Length > 7 ? Commit[..7] : Commit)}{(built is { } bt ? " · " + bt.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "")}{(environment is "live" ? "" : " · " + environment!.ToUpperInvariant())}";
        return new
        {
            product = Product, version = Version, commit = Commit, builtAt = BuiltAt, environment,
            deployedAt = release?.TryGetProperty("deployedAt", out var d) == true ? d.GetString() : null,
            release = release?.TryGetProperty("release", out var r) == true ? r.GetString() : null, label
        };
    }
}

public static class Text
{
    public static string Cut(string? s, int n) => s is null ? "" : s.Length <= n ? s : s[..n];
}

/// <summary>{docType, docNo, amount} applied by an allocation or a petty cash receipt/payment.</summary>
public sealed record AppliedDoc(string DocType, string DocNo, decimal Amount);

public static class Applied
{
    private static readonly JsonSerializerOptions Opt = new(JsonSerializerDefaults.Web);
    public static List<AppliedDoc> Read(string? json) =>
        string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<AppliedDoc>>(json, Opt) ?? [];
    public static string? Write(IEnumerable<AppliedDoc>? docs)
    {
        var list = (docs ?? []).Where(d => d.Amount != 0 && !string.IsNullOrWhiteSpace(d.DocNo)).ToList();
        return list.Count == 0 ? null : JsonSerializer.Serialize(list, Opt);
    }
}
