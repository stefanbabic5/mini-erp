using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using MiniErp.Catalog.Items;
using MiniErp.Catalog.Units;
using MiniErp.Catalog.VatExemptions;
using MiniErp.Platform.Database;
using MiniErp.Platform.Security;

namespace MiniErp.Catalog;

/// <summary>The Catalog module's tables, in the <c>catalog</c> schema.</summary>
internal sealed class CatalogDbContext(DbContextOptions<CatalogDbContext> options, ITenantContext tenantContext)
    : ModuleDbContext(options, tenantContext)
{
    public const string SchemaName = "catalog";

    protected override string Schema => SchemaName;

    public DbSet<Item> Items => Set<Item>();

    public DbSet<UnitOfMeasure> UnitsOfMeasure => Set<UnitOfMeasure>();

    public DbSet<VatExemptionReason> VatExemptionReasons => Set<VatExemptionReason>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Item>(item =>
        {
            item.ToTable("items");
            item.HasKey(i => i.Id);
            item.HasIndex(i => new { i.TenantId, i.Sku }).IsUnique();
            item.Property(i => i.Sku).HasMaxLength(Item.MaxSkuLength);
            item.Property(i => i.Name).HasMaxLength(Item.MaxNameLength);
            item.Property(i => i.UnitPrice).HasPrecision(18, 2);
            item.Property(i => i.VatRate).HasConversion<string>().HasMaxLength(10);
            item.HasOne<UnitOfMeasure>().WithMany().HasForeignKey(i => i.UnitOfMeasureId).OnDelete(DeleteBehavior.Restrict);
            item.HasOne<VatExemptionReason>().WithMany().HasForeignKey(i => i.VatExemptionReasonId).OnDelete(DeleteBehavior.Restrict);
            item.Property(i => i.Version).IsRowVersion();
        });

        modelBuilder.Entity<UnitOfMeasure>(unit =>
        {
            unit.ToTable("units_of_measure");
            unit.HasKey(u => u.Id);
            unit.HasIndex(u => new { u.TenantId, u.Code }).IsUnique();
            unit.Property(u => u.Code).HasMaxLength(UnitOfMeasure.MaxCodeLength);
            unit.Property(u => u.OfficialCode).HasMaxLength(UnitOfMeasure.MaxOfficialCodeLength);
            unit.Property(u => u.Version).IsRowVersion();
        });

        modelBuilder.Entity<VatExemptionReason>(reason =>
        {
            reason.ToTable("vat_exemption_reasons");
            reason.HasKey(r => r.Id);
            reason.HasIndex(r => new { r.TenantId, r.Code }).IsUnique();
            reason.Property(r => r.Code).HasMaxLength(VatExemptionReason.MaxCodeLength);
            reason.Property(r => r.Category).HasMaxLength(VatExemptionReason.MaxCategoryLength);
            reason.Property(r => r.TextSr).HasMaxLength(VatExemptionReason.MaxTextLength);
            reason.Property(r => r.TextEn).HasMaxLength(VatExemptionReason.MaxTextLength);
            reason.Property(r => r.Version).IsRowVersion();
        });
    }
}

/// <summary>Lets <c>dotnet ef</c> create the context to generate migrations.</summary>
internal sealed class CatalogDbContextDesignTimeFactory : IDesignTimeDbContextFactory<CatalogDbContext>
{
    public CatalogDbContext CreateDbContext(string[] args) =>
        new(DesignTimeDbContextOptions.Create<CatalogDbContext>(), DesignTimeDbContextOptions.TenantContext);
}
