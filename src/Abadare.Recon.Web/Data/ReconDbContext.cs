using Microsoft.EntityFrameworkCore;

namespace Abadare.Recon.Web.Data;

public sealed class ReconDbContext(DbContextOptions<ReconDbContext> options) : DbContext(options)
{
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<BankAccount> BankAccounts => Set<BankAccount>();
    public DbSet<StatementUpload> StatementUploads => Set<StatementUpload>();
    public DbSet<StatementLine> StatementLines => Set<StatementLine>();
    public DbSet<Party> Parties => Set<Party>();
    public DbSet<LedgerUpload> LedgerUploads => Set<LedgerUpload>();
    public DbSet<OpenEntry> OpenEntries => Set<OpenEntry>();
    public DbSet<PayerLink> PayerLinks => Set<PayerLink>();
    public DbSet<DayStatement> Days => Set<DayStatement>();
    public DbSet<Allocation> Allocations => Set<Allocation>();
    public DbSet<Cheque> Cheques => Set<Cheque>();
    public DbSet<PettyCashEntry> PettyCash => Set<PettyCashEntry>();
    public DbSet<CashCount> CashCounts => Set<CashCount>();
    public DbSet<ExpenseCategory> ExpenseCategories => Set<ExpenseCategory>();
    public DbSet<ExportBatch> Exports => Set<ExportBatch>();
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public bool IsSqlite => Database.ProviderName?.Contains("Sqlite", StringComparison.Ordinal) == true;

    protected override void ConfigureConventions(ModelConfigurationBuilder b)
    {
        b.Properties<decimal>().HavePrecision(19, 4);
        b.Properties<decimal?>().HavePrecision(19, 4);
        b.Properties<string>().HaveMaxLength(200);
        // SQLite (dev/test only) cannot sort or compare DateTimeOffset; store it as a sortable number there.
        if (IsSqlite)
        {
            b.Properties<DateTimeOffset>().HaveConversion<Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter>();
            b.Properties<DateTimeOffset?>().HaveConversion<Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter>();
        }
    }

    protected override void OnModelCreating(ModelBuilder m)
    {
        m.Entity<AppUser>(e =>
        {
            e.Property(x => x.Role).HasConversion<string>().HasMaxLength(30);
            e.HasIndex(x => x.Phone).IsUnique().HasFilter("[Phone] IS NOT NULL");
            e.Property(x => x.Phone).HasMaxLength(20);
            e.Property(x => x.PinHash).HasMaxLength(300);
            e.Property(x => x.BatchName).HasMaxLength(10);
        });
        m.Entity<BankAccount>(e => { e.Property(x => x.Id).HasMaxLength(40); e.Property(x => x.Currency).HasMaxLength(10); e.Property(x => x.Purpose).HasMaxLength(10); e.Property(x => x.BcBankCode).HasMaxLength(20); });
        m.Entity<StatementUpload>(e => e.HasIndex(x => x.BankAccountId));
        m.Entity<StatementLine>(e =>
        {
            e.Property(x => x.Details).HasMaxLength(500);
            e.Property(x => x.DedupKey).HasMaxLength(450);
            e.HasIndex(x => new { x.BankAccountId, x.DedupKey }).IsUnique();
            e.HasIndex(x => new { x.BankAccountId, x.TxnDate });
            e.HasIndex(x => x.Ref);
        });
        m.Entity<Party>(e => { e.HasKey(x => new { x.Kind, x.No }); e.Property(x => x.Kind).HasMaxLength(1); e.Property(x => x.No).HasMaxLength(20); e.Property(x => x.Phone).HasMaxLength(20); });
        m.Entity<LedgerUpload>(e => e.Property(x => x.Kind).HasMaxLength(1));
        m.Entity<OpenEntry>(e =>
        {
            e.Property(x => x.Kind).HasMaxLength(1); e.Property(x => x.PartyNo).HasMaxLength(20); e.Property(x => x.DocNo).HasMaxLength(40);
            e.Property(x => x.DocType).HasMaxLength(30); e.Property(x => x.Currency).HasMaxLength(10); e.Property(x => x.ExternalDocNo).HasMaxLength(40);
            e.HasIndex(x => new { x.Kind, x.PartyNo }); e.HasIndex(x => new { x.Kind, x.DocNo });
        });
        m.Entity<PayerLink>(e => { e.Property(x => x.Kind).HasMaxLength(1); e.Property(x => x.Key).HasMaxLength(120); e.Property(x => x.PartyNo).HasMaxLength(20); e.HasIndex(x => new { x.Kind, x.Key }).IsUnique(); });
        m.Entity<DayStatement>(e =>
        {
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(12);
            e.HasIndex(x => x.No).IsUnique(); e.HasIndex(x => new { x.BankAccountId, x.Date }).IsUnique();
            e.Property(x => x.Notes).HasMaxLength(2000); e.Property(x => x.ExchangeRate).HasPrecision(19, 6);
        });
        m.Entity<Allocation>(e =>
        {
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => x.DayId); e.HasIndex(x => x.LineId); e.HasIndex(x => x.ExportId);
            e.Property(x => x.AppliesJson).HasMaxLength(4000); e.Property(x => x.Note).HasMaxLength(500); e.Property(x => x.Basis).HasMaxLength(20);
        });
        m.Entity<Cheque>(e =>
        {
            e.HasIndex(x => x.Status); e.HasIndex(x => x.ChequeDate); e.Property(x => x.Status).HasMaxLength(12);
            e.Property(x => x.Note).HasMaxLength(500); e.Property(x => x.ForInvoices).HasMaxLength(300);
        });
        m.Entity<PettyCashEntry>(e =>
        {
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => x.No).IsUnique(); e.HasIndex(x => x.Date); e.HasIndex(x => x.ExportId);
            e.Property(x => x.AppliesJson).HasMaxLength(4000); e.Property(x => x.Description).HasMaxLength(300); e.Property(x => x.VoidReason).HasMaxLength(300);
            e.Property(x => x.Attachment).Metadata.SetMaxLength(null);
        });
        m.Entity<CashCount>(e => { e.Property(x => x.DenominationsJson).HasMaxLength(1000); e.Property(x => x.Reason).HasMaxLength(500); });
        m.Entity<ExpenseCategory>(e => { e.HasKey(x => x.Code); e.Property(x => x.Code).HasMaxLength(20); e.Property(x => x.GlAccount).HasMaxLength(20); });
        m.Entity<ExportBatch>(e => { e.Property(x => x.Journal).HasMaxLength(20); e.Property(x => x.CancelReason).HasMaxLength(500); });
        m.Entity<Setting>(e => { e.HasKey(x => x.Key); e.Property(x => x.Key).HasMaxLength(50); e.Property(x => x.Value).HasMaxLength(1000); });
        m.Entity<AuditLog>(e => { e.HasIndex(x => x.At); e.Property(x => x.Detail).HasMaxLength(2000); });
    }
}
