using System.Threading.RateLimiting;
using Abadare.Recon.Web.Auth;
using Abadare.Recon.Web.Data;
using Abadare.Recon.Web.Endpoints;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

var setupDatabase = args.Contains("--setup-database");
var builder = WebApplication.CreateBuilder(args.Where(a => a != "--setup-database").ToArray());

// SQL Server in production. "Database:Provider = Sqlite" is for a developer PC or automated tests only.
var useSqlite = string.Equals(builder.Configuration["Database:Provider"], "Sqlite", StringComparison.OrdinalIgnoreCase);
builder.Services.AddDbContext<ReconDbContext>(o =>
{
    var cs = builder.Configuration.GetConnectionString("Recon") ?? throw new InvalidOperationException("Connection string 'Recon' is missing.");
    if (useSqlite) o.UseSqlite(cs); else o.UseSqlServer(cs);
});
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = StatementEndpoints.MaxStatementBytes + 1024 * 1024);
builder.Services.Configure<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>(o => o.Limits.MaxRequestBodySize = 30 * 1024 * 1024);
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

// Cookie encryption keys: keep them in a folder on the server so sign-ins survive restarts.
var keysPath = builder.Configuration["DataProtection:KeysPath"];
var dp = builder.Services.AddDataProtection().SetApplicationName("AbadareReconPortal");
if (!string.IsNullOrWhiteSpace(keysPath))
{
    dp.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
    if (OperatingSystem.IsWindows()) dp.ProtectKeysWithDpapi();
}

builder.Services.AddPortalAuth(builder.Environment);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(AuthEndpoints.LoginRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

// Compress JSON, scripts and styles (statement detail and lookups shrink ~5x; matters on slower branch links).
builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true;
    o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
    o.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes.Concat(["application/json", "text/javascript"]);
});
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ReconDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    // "--setup-database": create or update the database and load the starting data, then exit.
    // Run by an administrator during deployment, so the website itself never needs rights to change tables.
    if (setupDatabase || app.Configuration.GetValue("Database:MigrateAndSeedOnStartup", false))
    {
        if (db.IsSqlite) await db.Database.EnsureCreatedAsync(); else await db.Database.MigrateAsync();
        await DbSeeder.SeedAsync(db, logger);
    }
    await BootstrapAdmin.RunAsync(db, app.Configuration, logger);
    if (setupDatabase)
    {
        if (!db.IsSqlite)
        {
            var applied = await db.Database.GetAppliedMigrationsAsync();
            logger.LogWarning("Database ready: {Count} migrations applied, latest {Latest}.", applied.Count(), applied.LastOrDefault());
        }
        return;
    }
}

if (!app.Environment.IsDevelopment() && !app.Configuration.GetValue("AllowHttp", false))
{
    app.UseHsts();
    // /api/health stays on plain HTTP too, so the deploy script can check the site on the server before DNS and HTTPS exist.
    app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/api/health"), b => b.UseHttpsRedirection());
}

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["Referrer-Policy"] = "no-referrer";
    h["X-Frame-Options"] = "DENY";
    h["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: blob:; style-src 'self'; script-src 'self'; connect-src 'self'; worker-src 'self'; frame-src 'self' blob:; object-src 'none'; frame-ancestors 'self'; base-uri 'none'; form-action 'self'";
    if (ctx.Request.Path.StartsWithSegments("/api")) h.CacheControl = "no-store";
    await next();
});

app.UseResponseCompression();
app.UseDefaultFiles();
var contentTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
contentTypes.Mappings[".mjs"] = "text/javascript";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = contentTypes,
    OnPrepareResponse = c =>
    {
        if (c.File.Name is "index.html" or "app.js" or "app.css") c.Context.Response.Headers.CacheControl = "no-cache";
    }
});

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapLookupEndpoints(app.Environment);
app.MapAuthEndpoints();
app.MapStatementEndpoints();
app.MapDayEndpoints();
app.MapChequeEndpoints();
app.MapPettyCashEndpoints();
app.MapReportEndpoints();
app.MapAdminEndpoints();
Abadare.Recon.Web.Services.Exports.MapExportEndpoints(app);
app.MapFallbackToFile("index.html");

app.Run();

public partial class Program;
