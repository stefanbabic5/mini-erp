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
            order.Property(o => o.Version).IsRowVersion();
        });
    }
}

/// <summary>Lets <c>dotnet ef</c> create the context to generate migrations.</summary>
internal sealed class SalesDbContextDesignTimeFactory : IDesignTimeDbContextFactory<SalesDbContext>
{
    public SalesDbContext CreateDbContext(string[] args) =>
        new(DesignTimeDbContextOptions.Create<SalesDbContext>(), DesignTimeDbContextOptions.TenantContext);
}
