using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using MiniErp.Inventory.Warehouses;
using MiniErp.Platform.Database;
using MiniErp.Platform.Security;

namespace MiniErp.Inventory;

/// <summary>The Inventory module's tables, in the <c>inventory</c> schema.</summary>
internal sealed class InventoryDbContext(DbContextOptions<InventoryDbContext> options, ITenantContext tenantContext)
    : ModuleDbContext(options, tenantContext)
{
    public const string SchemaName = "inventory";

    protected override string Schema => SchemaName;

    public DbSet<Warehouse> Warehouses => Set<Warehouse>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Warehouse>(warehouse =>
        {
            warehouse.ToTable("warehouses");
            warehouse.HasKey(w => w.Id);
            warehouse.HasIndex(w => new { w.TenantId, w.Code }).IsUnique();
            warehouse.Property(w => w.Code).HasMaxLength(Warehouse.MaxCodeLength);
            warehouse.Property(w => w.Name).HasMaxLength(Warehouse.MaxNameLength);
            warehouse.Property(w => w.Version).IsRowVersion();
        });
    }
}

/// <summary>Lets <c>dotnet ef</c> create the context to generate migrations.</summary>
internal sealed class InventoryDbContextDesignTimeFactory : IDesignTimeDbContextFactory<InventoryDbContext>
{
    public InventoryDbContext CreateDbContext(string[] args) =>
        new(DesignTimeDbContextOptions.Create<InventoryDbContext>(), DesignTimeDbContextOptions.TenantContext);
}
