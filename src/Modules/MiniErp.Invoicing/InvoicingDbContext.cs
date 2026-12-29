using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using MiniErp.Invoicing.EInvoicing;
using MiniErp.Invoicing.Invoices;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Database;
using MiniErp.Platform.Printing;
using MiniErp.Platform.Security;

namespace MiniErp.Invoicing;

/// <summary>The Invoicing module's tables, in the <c>invoicing</c> schema.</summary>
internal sealed class InvoicingDbContext(DbContextOptions<InvoicingDbContext> options, ITenantContext tenantContext)
    : ModuleDbContext(options, tenantContext)
{
    public const string SchemaName = "invoicing";

    protected override string Schema => SchemaName;

    public DbSet<PostedInvoice> Invoices => Set<PostedInvoice>();

    public DbSet<EInvoicingKey> EInvoicingKeys => Set<EInvoicingKey>();

    public DbSet<EInvoiceSubmission> EInvoiceSubmissions => Set<EInvoiceSubmission>();

    public DbSet<EInvoiceStatusReading> EInvoiceStatusReadings => Set<EInvoiceStatusReading>();

    public DbSet<EInvoiceAttempt> EInvoiceAttempts => Set<EInvoiceAttempt>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PostedInvoice>(invoice =>
        {
            invoice.ToTable("posted_invoices");
            invoice.HasKey(i => i.Id);
            invoice.HasIndex(i => new { i.TenantId, i.No }).IsUnique();
            invoice.HasIndex(i => i.SalesOrderId);
            invoice.Property(i => i.No).HasMaxLength(PostedInvoice.MaxNoLength);
            invoice.Property(i => i.SalesOrderNo).HasMaxLength(PostedInvoice.MaxSalesOrderNoLength);
            invoice.Property(i => i.SellerName).HasMaxLength(PostedInvoice.MaxCompanyNameLength);
            invoice.Property(i => i.SellerTaxId).HasMaxLength(9).IsFixedLength();
            invoice.Property(i => i.SellerRegistrationNo).HasMaxLength(8).IsFixedLength();
            invoice.Property(i => i.SellerAddress).HasMaxLength(SerbianAddress.MaxAddressLength);
            invoice.Property(i => i.SellerPostalCode).HasMaxLength(SerbianAddress.PostalCodeLength);
            invoice.Property(i => i.SellerCity).HasMaxLength(SerbianAddress.MaxCityLength);
            invoice.Property(i => i.CustomerName).HasMaxLength(PostedInvoice.MaxCompanyNameLength);
            invoice.Property(i => i.CustomerTaxId).HasMaxLength(9).IsFixedLength();
            invoice.Property(i => i.CustomerRegistrationNo).HasMaxLength(8);
            invoice.Property(i => i.CustomerAddress).HasMaxLength(SerbianAddress.MaxAddressLength);
            invoice.Property(i => i.CustomerPostalCode).HasMaxLength(SerbianAddress.PostalCodeLength);
            invoice.Property(i => i.CustomerCity).HasMaxLength(SerbianAddress.MaxCityLength);
            invoice.Property(i => i.CustomerLanguage).HasMaxLength(DocumentLanguages.MaxLength);
            invoice.Property(i => i.PaymentTermsCode).HasMaxLength(PostedInvoice.MaxPaymentTermsCodeLength);
            invoice.Property(i => i.NetAmount).HasPrecision(18, 2);
            invoice.Property(i => i.VatAmount).HasPrecision(18, 2);
            invoice.Property(i => i.GrossAmount).HasPrecision(18, 2);
            invoice.Property(i => i.PostedBy).HasMaxLength(PostedInvoice.MaxPostedByLength);
            invoice.HasMany(i => i.Lines).WithOne().HasForeignKey(l => l.InvoiceId).OnDelete(DeleteBehavior.Restrict);
            invoice.Navigation(i => i.Lines).HasField("_lines");
            invoice.HasMany(i => i.VatAmounts).WithOne().HasForeignKey(v => v.InvoiceId).OnDelete(DeleteBehavior.Restrict);
            invoice.Navigation(i => i.VatAmounts).HasField("_vatAmounts");
        });

        modelBuilder.Entity<PostedInvoiceLine>(line =>
        {
            line.ToTable("posted_invoice_lines");
            line.HasKey(l => l.Id);
            line.HasIndex(l => new { l.InvoiceId, l.LineNo }).IsUnique();
            line.Property(l => l.Sku).HasMaxLength(PostedInvoiceLine.MaxSkuLength);
            line.Property(l => l.ItemName).HasMaxLength(PostedInvoiceLine.MaxItemNameLength);
            line.Property(l => l.Quantity).HasPrecision(18, 3);
            line.Property(l => l.UnitPrice).HasPrecision(18, 2);
            line.Property(l => l.VatRate).HasMaxLength(PostedInvoiceLine.MaxVatRateLength);
            line.Property(l => l.UnitOfMeasureCode).HasMaxLength(PostedInvoiceLine.MaxUnitOfMeasureCodeLength);
            line.Property(l => l.UnitOfMeasureOfficialCode).HasMaxLength(PostedInvoiceLine.MaxUnitOfMeasureOfficialCodeLength);
            line.Property(l => l.VatExemptionCode).HasMaxLength(PostedInvoiceLine.MaxVatExemptionCodeLength);
            line.Property(l => l.VatExemptionCategory).HasMaxLength(PostedInvoiceLine.MaxVatExemptionCategoryLength);
            line.Property(l => l.VatExemptionTextSr).HasMaxLength(PostedInvoiceLine.MaxVatExemptionTextLength);
            line.Property(l => l.VatExemptionTextEn).HasMaxLength(PostedInvoiceLine.MaxVatExemptionTextLength);
            line.Property(l => l.VatPercent).HasPrecision(5, 2);
            line.Property(l => l.NetAmount).HasPrecision(18, 2);
            line.HasMany(l => l.Shipments).WithOne().HasForeignKey(s => s.InvoiceLineId).OnDelete(DeleteBehavior.Restrict);
            line.Navigation(l => l.Shipments).HasField("_shipments");
        });

        modelBuilder.Entity<PostedInvoiceLineShipment>(shipment =>
        {
            shipment.ToTable("posted_invoice_line_shipments");
            shipment.HasKey(s => new { s.InvoiceLineId, s.ShipmentId });
            shipment.Property(s => s.ShipmentNo).HasMaxLength(PostedInvoiceLineShipment.MaxShipmentNoLength);
            shipment.Property(s => s.Quantity).HasPrecision(18, 3);
        });

        modelBuilder.Entity<PostedInvoiceVatAmount>(vat =>
        {
            vat.ToTable("posted_invoice_vat_amounts");
            vat.HasKey(v => new { v.InvoiceId, v.VatRate, v.VatPercent });
            vat.Property(v => v.VatRate).HasMaxLength(PostedInvoiceLine.MaxVatRateLength);
            vat.Property(v => v.VatPercent).HasPrecision(5, 2);
            vat.Property(v => v.NetAmount).HasPrecision(18, 2);
            vat.Property(v => v.VatAmount).HasPrecision(18, 2);
        });

        modelBuilder.Entity<EInvoicingKey>(key =>
        {
            key.ToTable("e_invoicing_keys");
            key.HasKey(k => k.TenantId); // one key per tenant
            key.Property(k => k.TenantId).ValueGeneratedNever(); // the tenant interceptor sets it
            key.Property(k => k.Encrypted).HasMaxLength(EInvoicingKey.MaxEncryptedLength);
            key.Property(k => k.Version).IsRowVersion();
        });

        modelBuilder.Entity<EInvoiceSubmission>(submission =>
        {
            submission.ToTable("e_invoice_submissions");
            submission.HasKey(s => s.InvoiceId);
            submission.Property(s => s.InvoiceId).ValueGeneratedNever();
            submission.HasOne<PostedInvoice>().WithOne().HasForeignKey<EInvoiceSubmission>(s => s.InvoiceId).OnDelete(DeleteBehavior.Restrict);
            submission.HasIndex(s => new { s.TenantId, s.Status, s.InvoiceId });
            submission.HasIndex(s => new { s.TenantId, s.SalesInvoiceId });
            submission.Property(s => s.DecisionComment).HasMaxLength(EInvoiceAttempt.MaxErrorLength);
            submission.Property(s => s.InvoiceNo).HasMaxLength(PostedInvoice.MaxNoLength);
            submission.Property(s => s.Status).HasConversion<string>().HasMaxLength(20);
            submission.Property(s => s.BankAccountNo).HasMaxLength(EInvoiceSubmission.MaxBankAccountNoLength);
            submission.Property(s => s.RequestedBy).HasMaxLength(PostedInvoice.MaxPostedByLength);
            submission.Property(s => s.Version).IsRowVersion();
        });

        modelBuilder.Entity<EInvoiceStatusReading>(reading =>
        {
            reading.ToTable("e_invoice_status_readings");
            reading.HasKey(r => r.TenantId); // one per tenant
            reading.Property(r => r.TenantId).ValueGeneratedNever(); // the tenant interceptor sets it
            reading.Property(r => r.Error).HasMaxLength(EInvoiceAttempt.MaxErrorLength);
            reading.Property(r => r.Version).IsRowVersion();
        });

        modelBuilder.Entity<EInvoiceAttempt>(attempt =>
        {
            attempt.ToTable("e_invoice_attempts");
            attempt.HasKey(a => a.Id);
            attempt.HasOne<EInvoiceSubmission>().WithMany().HasForeignKey(a => a.InvoiceId).OnDelete(DeleteBehavior.Restrict);
            attempt.Property(a => a.Outcome).HasConversion<string>().HasMaxLength(20);
            attempt.Property(a => a.ErrorCode).HasMaxLength(EInvoiceAttempt.MaxErrorCodeLength);
            attempt.Property(a => a.Error).HasMaxLength(EInvoiceAttempt.MaxErrorLength);
            attempt.Property(a => a.RequestedBy).HasMaxLength(PostedInvoice.MaxPostedByLength);
        });
    }
}

/// <summary>Lets <c>dotnet ef</c> create the context to generate migrations.</summary>
internal sealed class InvoicingDbContextDesignTimeFactory : IDesignTimeDbContextFactory<InvoicingDbContext>
{
    public InvoicingDbContext CreateDbContext(string[] args) =>
        new(DesignTimeDbContextOptions.Create<InvoicingDbContext>(), DesignTimeDbContextOptions.TenantContext);
}
