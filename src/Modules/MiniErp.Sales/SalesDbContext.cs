using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Database;
using MiniErp.Platform.Printing;
using MiniErp.Platform.Security;
using MiniErp.Sales.Customers;
using MiniErp.Sales.Orders;
using MiniErp.Sales.Payments;
using MiniErp.Sales.Shipments;

namespace MiniErp.Sales;

/// <summary>The Sales module's tables, in the <c>sales</c> schema.</summary>
internal sealed class SalesDbContext(DbContextOptions<SalesDbContext> options, ITenantContext tenantContext)
    : ModuleDbContext(options, tenantContext)
{
    public const string SchemaName = "sales";

    protected override string Schema => SchemaName;

    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<PaymentTerms> PaymentTerms => Set<PaymentTerms>();

    public DbSet<SalesOrder> SalesOrders => Set<SalesOrder>();

    public DbSet<PostedShipment> Shipments => Set<PostedShipment>();

    public DbSet<PostedShipmentReversal> ShipmentReversals => Set<PostedShipmentReversal>();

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
            customer.Property(c => c.Address).HasMaxLength(SerbianAddress.MaxAddressLength);
            customer.Property(c => c.PostalCode).HasMaxLength(SerbianAddress.PostalCodeLength);
            customer.Property(c => c.City).HasMaxLength(SerbianAddress.MaxCityLength);
            customer.Property(c => c.Email).HasMaxLength(Customer.MaxEmailLength);
            customer.Property(c => c.Language).HasMaxLength(DocumentLanguages.MaxLength);
            customer.HasOne<PaymentTerms>().WithMany().HasForeignKey(c => c.PaymentTermsId).OnDelete(DeleteBehavior.Restrict);
            customer.Property(c => c.Version).IsRowVersion();
        });

        modelBuilder.Entity<PaymentTerms>(terms =>
        {
            terms.ToTable("payment_terms");
            terms.HasKey(t => t.Id);
            terms.HasIndex(t => new { t.TenantId, t.Code }).IsUnique();
            terms.Property(t => t.Code).HasMaxLength(Payments.PaymentTerms.MaxCodeLength);
            terms.Property(t => t.Name).HasMaxLength(Payments.PaymentTerms.MaxNameLength);
            terms.Property(t => t.Version).IsRowVersion();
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
            order.Property(o => o.CustomerRegistrationNo).HasMaxLength(8);
            order.Property(o => o.CustomerAddress).HasMaxLength(SerbianAddress.MaxAddressLength);
            order.Property(o => o.CustomerPostalCode).HasMaxLength(SerbianAddress.PostalCodeLength);
            order.Property(o => o.CustomerCity).HasMaxLength(SerbianAddress.MaxCityLength);
            order.Property(o => o.CustomerLanguage).HasMaxLength(DocumentLanguages.MaxLength);
            order.Property(o => o.PaymentTermsCode).HasMaxLength(Payments.PaymentTerms.MaxCodeLength);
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
            line.ToTable("sales_order_lines", table =>
            {
                table.HasCheckConstraint(
                    SalesOrderLine.ShippedAndClosedWithinQuantityConstraint,
                    "quantity_shipped >= 0 AND quantity_closed >= 0 AND quantity_shipped + quantity_closed <= quantity");
                table.HasCheckConstraint(
                    SalesOrderLine.InvoicedWithinShippedConstraint,
                    "quantity_invoiced >= 0 AND quantity_invoiced <= quantity_shipped");
            });
            line.HasKey(l => l.Id);
            // The entity sets its own id. Without this EF Core takes a new line that already has an id
            // for an existing row and sends an UPDATE instead of an INSERT.
            line.Property(l => l.Id).ValueGeneratedNever();
            line.HasIndex(l => new { l.OrderId, l.LineNo }).IsUnique();
            line.HasIndex(l => new { l.OrderId, l.ItemId }).IsUnique();
            line.Property(l => l.Sku).HasMaxLength(SalesOrderLine.MaxSkuLength);
            line.Property(l => l.ItemName).HasMaxLength(SalesOrderLine.MaxItemNameLength);
            line.Property(l => l.Quantity).HasPrecision(18, 3);
            line.Property(l => l.QuantityShipped).HasPrecision(18, 3);
            line.Property(l => l.QuantityClosed).HasPrecision(18, 3);
            line.Property(l => l.QuantityInvoiced).HasPrecision(18, 3);
            line.Ignore(l => l.QuantityOutstanding);
            line.Ignore(l => l.QuantityToInvoice);
            line.Property(l => l.UnitPrice).HasPrecision(18, 2);
            line.Property(l => l.VatRate).HasMaxLength(SalesOrderLine.MaxVatRateLength);
            line.Property(l => l.UnitOfMeasureCode).HasMaxLength(SalesOrderLine.MaxUnitOfMeasureCodeLength);
            line.Property(l => l.UnitOfMeasureOfficialCode).HasMaxLength(SalesOrderLine.MaxUnitOfMeasureOfficialCodeLength);
            line.Property(l => l.VatExemptionCode).HasMaxLength(SalesOrderLine.MaxVatExemptionCodeLength);
            line.Property(l => l.VatExemptionCategory).HasMaxLength(SalesOrderLine.MaxVatExemptionCategoryLength);
            line.Property(l => l.VatExemptionTextSr).HasMaxLength(SalesOrderLine.MaxVatExemptionTextLength);
            line.Property(l => l.VatExemptionTextEn).HasMaxLength(SalesOrderLine.MaxVatExemptionTextLength);
            line.Property(l => l.VatPercent).HasPrecision(5, 2);
            line.Property(l => l.NetAmount).HasPrecision(18, 2);
            line.Property(l => l.VatAmount).HasPrecision(18, 2);
            line.Property(l => l.GrossAmount).HasPrecision(18, 2);
        });

        modelBuilder.Entity<PostedShipment>(shipment =>
        {
            shipment.ToTable("posted_shipments");
            shipment.HasKey(s => s.Id);
            shipment.HasIndex(s => new { s.TenantId, s.No }).IsUnique();
            shipment.HasOne<SalesOrder>().WithMany().HasForeignKey(s => s.SalesOrderId).OnDelete(DeleteBehavior.Restrict);
            shipment.HasOne<Customer>().WithMany().HasForeignKey(s => s.CustomerId).OnDelete(DeleteBehavior.Restrict);
            shipment.Property(s => s.No).HasMaxLength(PostedShipment.MaxNoLength);
            shipment.Property(s => s.SalesOrderNo).HasMaxLength(SalesOrder.MaxNoLength);
            shipment.Property(s => s.CustomerName).HasMaxLength(Customer.MaxNameLength);
            shipment.Property(s => s.CustomerTaxId).HasMaxLength(9).IsFixedLength();
            shipment.Property(s => s.CustomerAddress).HasMaxLength(SerbianAddress.MaxAddressLength);
            shipment.Property(s => s.CustomerPostalCode).HasMaxLength(SerbianAddress.PostalCodeLength);
            shipment.Property(s => s.CustomerCity).HasMaxLength(SerbianAddress.MaxCityLength);
            shipment.Property(s => s.PostedBy).HasMaxLength(PostedShipment.MaxPostedByLength);
            shipment.HasMany(s => s.Lines).WithOne().HasForeignKey(l => l.ShipmentId).OnDelete(DeleteBehavior.Restrict);
            shipment.Navigation(s => s.Lines).HasField("_lines");
        });

        modelBuilder.Entity<PostedShipmentLine>(line =>
        {
            line.ToTable("posted_shipment_lines");
            line.HasKey(l => l.Id);
            line.HasIndex(l => new { l.ShipmentId, l.LineNo }).IsUnique();
            // An order line that has been shipped cannot be deleted.
            line.HasOne<SalesOrderLine>().WithMany().HasForeignKey(l => l.SalesOrderLineId).OnDelete(DeleteBehavior.Restrict);
            line.Property(l => l.Sku).HasMaxLength(SalesOrderLine.MaxSkuLength);
            line.Property(l => l.ItemName).HasMaxLength(SalesOrderLine.MaxItemNameLength);
            line.Property(l => l.Quantity).HasPrecision(18, 3);
        });

        modelBuilder.Entity<PostedShipmentReversal>(reversal =>
        {
            reversal.ToTable("posted_shipment_reversals");
            reversal.HasKey(r => r.Id);
            reversal.HasIndex(r => new { r.TenantId, r.No }).IsUnique();
            reversal.HasOne<PostedShipment>().WithMany().HasForeignKey(r => r.ShipmentId).OnDelete(DeleteBehavior.Restrict);
            reversal.HasOne<SalesOrder>().WithMany().HasForeignKey(r => r.SalesOrderId).OnDelete(DeleteBehavior.Restrict);
            reversal.Property(r => r.No).HasMaxLength(PostedShipmentReversal.MaxNoLength);
            reversal.Property(r => r.ShipmentNo).HasMaxLength(PostedShipment.MaxNoLength);
            reversal.Property(r => r.SalesOrderNo).HasMaxLength(SalesOrder.MaxNoLength);
            reversal.Property(r => r.Reason).HasMaxLength(PostedShipmentReversal.MaxReasonLength);
            reversal.Property(r => r.PostedBy).HasMaxLength(PostedShipment.MaxPostedByLength);
            reversal.HasMany(r => r.Lines).WithOne().HasForeignKey(l => l.ReversalId).OnDelete(DeleteBehavior.Restrict);
            reversal.Navigation(r => r.Lines).HasField("_lines");
        });

        modelBuilder.Entity<PostedShipmentReversalLine>(line =>
        {
            line.ToTable("posted_shipment_reversal_lines");
            line.HasKey(l => l.Id);
            line.HasIndex(l => new { l.ReversalId, l.LineNo }).IsUnique();
            line.HasOne<PostedShipmentLine>().WithMany().HasForeignKey(l => l.ShipmentLineId).OnDelete(DeleteBehavior.Restrict);
            line.Property(l => l.Sku).HasMaxLength(SalesOrderLine.MaxSkuLength);
            line.Property(l => l.ItemName).HasMaxLength(SalesOrderLine.MaxItemNameLength);
            line.Property(l => l.Quantity).HasPrecision(18, 3);
        });
    }
}

/// <summary>Lets <c>dotnet ef</c> create the context to generate migrations.</summary>
internal sealed class SalesDbContextDesignTimeFactory : IDesignTimeDbContextFactory<SalesDbContext>
{
    public SalesDbContext CreateDbContext(string[] args) =>
        new(DesignTimeDbContextOptions.Create<SalesDbContext>(), DesignTimeDbContextOptions.TenantContext);
}
