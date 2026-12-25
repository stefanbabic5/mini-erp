using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using MiniErp.Platform.Database;
using MiniErp.Platform.Security;
using MiniErp.Sales.Customers;
using MiniErp.Sales.Orders;

namespace MiniErp.Sales;

/// <summary>The Sales module's tables, in the <c>sales</c> schema.</summary>
internal sealed class SalesDbContext(DbContextOptions<SalesDbContext> options, ITenantContext tenantContext)
    : ModuleDbContext(options, tenantContext)
{
    public const string SchemaName = "sales";

    protected override string Schema => SchemaName;

    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<SalesOrder> SalesOrders => Set<SalesOrder>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Customer>(customer =>
        {
            customer.ToTable("customers");
            customer.HasKey(c => c.Id);
            customer.HasIndex(c => new { c.TenantId, c.No }).IsUnique();
            customer.HasIndex(c => new { c.TenantId, c.TaxId }).IsUnique();
            customer.Property(c => c.No).HasMaxLength(Customer.MaxNoLength);
            customer.Property(c => c.Name).HasMaxLength(Customer.MaxNameLength);
            customer.Property(c => c.TaxId).HasMaxLength(9).IsFixedLength();
            customer.Property(c => c.RegistrationNo).HasMaxLength(8).IsFixedLength();
            customer.Property(c => c.Address).HasMaxLength(Customer.MaxAddressLength);
            customer.Property(c => c.Email).HasMaxLength(Customer.MaxEmailLength);
            customer.Property(c => c.Version).IsRowVersion();
        });

        modelBuilder.Entity<SalesOrder>(order =>
        {
            order.ToTable("sales_orders");
            order.HasKey(o => o.Id);
            order.HasIndex(o => new { o.TenantId, o.No }).IsUnique();
            order.HasOne<Customer>().WithMany().HasForeignKey(o => o.CustomerId).OnDelete(DeleteBehavior.Restrict);
            order.Property(o => o.No).HasMaxLength(SalesOrder.MaxNoLength);
            order.Property(o => o.CustomerName).HasMaxLength(Customer.MaxNameLength);
            order.Property(o => o.CustomerTaxId).HasMaxLength(9).IsFixedLength();
            order.Property(o => o.CustomerAddress).HasMaxLength(Customer.MaxAddressLength);
            order.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
            order.Property(o => o.NetAmount).HasPrecision(18, 2);
            order.Property(o => o.VatAmount).HasPrecision(18, 2);
            order.Property(o => o.GrossAmount).HasPrecision(18, 2);
            order.Property(o => o.Version).IsRowVersion();
            // A line removed from the order is deleted. The order itself never is (no DELETE grant).
            order.HasMany(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId).OnDelete(DeleteBehavior.Cascade);
            order.Navigation(o => o.Lines).HasField("_lines");
        });

        modelBuilder.Entity<SalesOrderLine>(line =>
        {
            line.ToTable("sales_order_lines");
            line.HasKey(l => l.Id);
            // The entity sets its own id. Without this EF Core takes a new line that already has an id
            // for an existing row and sends an UPDATE instead of an INSERT.
            line.Property(l => l.Id).ValueGeneratedNever();
            line.HasIndex(l => new { l.OrderId, l.LineNo }).IsUnique();
            line.HasIndex(l => new { l.OrderId, l.ItemId }).IsUnique();
            line.Property(l => l.Sku).HasMaxLength(SalesOrderLine.MaxSkuLength);
            line.Property(l => l.ItemName).HasMaxLength(SalesOrderLine.MaxItemNameLength);
            line.Property(l => l.Quantity).HasPrecision(18, 3);
            line.Property(l => l.UnitPrice).HasPrecision(18, 2);
            line.Property(l => l.VatRate).HasMaxLength(SalesOrderLine.MaxVatRateLength);
            line.Property(l => l.VatPercent).HasPrecision(5, 2);
            line.Property(l => l.NetAmount).HasPrecision(18, 2);
            line.Property(l => l.VatAmount).HasPrecision(18, 2);
            line.Property(l => l.GrossAmount).HasPrecision(18, 2);
        });
    }
}

/// <summary>Lets <c>dotnet ef</c> create the context to generate migrations.</summary>
internal sealed class SalesDbContextDesignTimeFactory : IDesignTimeDbContextFactory<SalesDbContext>
{
    public SalesDbContext CreateDbContext(string[] args) =>
        new(DesignTimeDbContextOptions.Create<SalesDbContext>(), DesignTimeDbContextOptions.TenantContext);
}
