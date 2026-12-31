using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using MiniErp.Platform.Auditing;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Database;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Numbering;
using MiniErp.Platform.Outbox;
using MiniErp.Platform.Security;

namespace MiniErp.Platform;

/// <summary>Platform's own tables, in the <c>platform</c> schema.</summary>
internal sealed class PlatformDbContext(DbContextOptions<PlatformDbContext> options, ITenantContext tenantContext)
    : ModuleDbContext(options, tenantContext)
{
    public const string SchemaName = "platform";

    protected override string Schema => SchemaName;

    public DbSet<NumberSeries> NumberSeries => Set<NumberSeries>();

    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    public DbSet<CompanyInformation> CompanyInformation => Set<CompanyInformation>();

    public DbSet<BankAccount> BankAccounts => Set<BankAccount>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    public DbSet<AuditSettings> AuditSettings => Set<AuditSettings>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NumberSeries>(series =>
        {
            series.ToTable("number_series");
            series.HasKey(s => new { s.TenantId, s.Code, s.Year });
            series.Property(s => s.Code).HasMaxLength(10);
            series.Property(s => s.Prefix).HasMaxLength(Numbering.NumberSeries.MaxPrefixLength);
            series.Ignore(s => s.NextNumberPreview);
        });

        modelBuilder.Entity<IdempotencyRecord>(record =>
        {
            record.ToTable("idempotency_records");
            record.HasKey(r => new { r.TenantId, r.Key }).HasName(IdempotencyRecord.PrimaryKey);
            record.Property(r => r.Key).HasMaxLength(IdempotencyRecord.MaxKeyLength);
            record.Property(r => r.RequestHash).HasMaxLength(64);
            record.Property(r => r.ResponseBody).HasColumnType("jsonb");
            record.Property(r => r.ResponseETag).HasColumnName("response_etag");
        });

        modelBuilder.Entity<CompanyInformation>(company =>
        {
            company.ToTable("company_information");
            company.HasKey(c => c.TenantId); // one company per tenant
            company.Property(c => c.TenantId).ValueGeneratedNever(); // the tenant interceptor sets it
            company.Property(c => c.Name).HasMaxLength(Companies.CompanyInformation.MaxNameLength);
            company.Property(c => c.TaxId).HasMaxLength(9);
            company.Property(c => c.RegistrationNo).HasMaxLength(8);
            company.Property(c => c.Address).HasMaxLength(SerbianAddress.MaxAddressLength);
            company.Property(c => c.PostalCode).HasMaxLength(SerbianAddress.PostalCodeLength);
            company.Property(c => c.City).HasMaxLength(SerbianAddress.MaxCityLength);
            company.Property(c => c.Version).IsRowVersion();
        });

        modelBuilder.Entity<BankAccount>(account =>
        {
            account.ToTable("bank_accounts");
            account.HasKey(a => a.Id);
            account.HasIndex(a => new { a.TenantId, a.AccountNo }).IsUnique().HasDatabaseName(BankAccountEndpoints.AccountNoIndex);
            // Only the main accounts are in this index, so a tenant can have one (BR-21).
            account.HasIndex(a => a.TenantId).IsUnique().HasFilter("is_main").HasDatabaseName(BankAccountEndpoints.MainIndex);
            account.Property(a => a.BankName).HasMaxLength(BankAccount.MaxBankNameLength);
            account.Property(a => a.AccountNo).HasMaxLength(SerbianBankAccountNo.Length);
            account.Property(a => a.Version).IsRowVersion();
        });

        modelBuilder.Entity<OutboxMessage>(message =>
        {
            message.ToTable("outbox_messages");
            message.HasKey(m => m.Id);
            // The dispatcher looks for due messages of all tenants every few seconds, among open ones only (ADR-0019).
            message.HasIndex(m => m.NextAttemptAt).HasFilter("processed_at IS NULL AND failed_at IS NULL").HasDatabaseName("ix_outbox_messages_open");
            // The list of a tenant's failed messages.
            message.HasIndex(m => new { m.TenantId, m.Id }).HasFilter("failed_at IS NOT NULL").HasDatabaseName("ix_outbox_messages_failed");
            message.Property(m => m.Type).HasMaxLength(OutboxMessage.MaxTypeLength);
            message.Property(m => m.Payload).HasColumnType("jsonb");
            message.Property(m => m.TraceParent).HasMaxLength(OutboxMessage.TraceParentLength);
            message.Property(m => m.LastError).HasMaxLength(OutboxMessage.MaxErrorLength);
            message.Property(m => m.Version).IsRowVersion();
        });

        modelBuilder.Entity<AuditEntry>(entry =>
        {
            entry.ToTable("audit_entries");
            entry.HasKey(e => new { e.TenantId, e.Id }); // the list of a tenant, newest first, and the clean-up
            entry.Property(e => e.Id).HasDefaultValueSql("uuidv7()");
            entry.Property(e => e.ChangedAt).HasDefaultValueSql("clock_timestamp()"); // now() is the start of the transaction
            entry.HasIndex(e => new { e.TenantId, e.TableName, e.RowId, e.Id }).HasDatabaseName("ix_audit_entries_row");
            entry.HasIndex(e => new { e.TenantId, e.ParentId, e.Id }).HasFilter("parent_id IS NOT NULL").HasDatabaseName("ix_audit_entries_parent");
            entry.Property(e => e.Changes).HasColumnType("jsonb");
        });

        modelBuilder.Entity<AuditSettings>(settings =>
        {
            settings.ToTable("audit_settings", table => table.HasCheckConstraint(
                "ck_audit_settings_keep_months", $"keep_months BETWEEN {Auditing.AuditSettings.MinKeepMonths} AND {Auditing.AuditSettings.MaxKeepMonths}"));
            settings.HasKey(s => s.TenantId);
            settings.Property(s => s.TenantId).ValueGeneratedNever(); // the tenant interceptor sets it
            settings.Property(s => s.Version).IsRowVersion();
        });
    }
}

/// <summary>Lets <c>dotnet ef</c> create the context to generate migrations.</summary>
internal sealed class PlatformDbContextDesignTimeFactory : IDesignTimeDbContextFactory<PlatformDbContext>
{
    public PlatformDbContext CreateDbContext(string[] args) =>
        new(DesignTimeDbContextOptions.Create<PlatformDbContext>(), DesignTimeDbContextOptions.TenantContext);
}
