using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using MiniErp.Inventory.Adjustments;
using MiniErp.Inventory.Ledger;
using MiniErp.Inventory.Receipts;
using MiniErp.Inventory.Reservations;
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

    public DbSet<InventoryLedgerEntry> LedgerEntries => Set<InventoryLedgerEntry>();

    public DbSet<InventoryBalance> Balances => Set<InventoryBalance>();

    public DbSet<Reservation> Reservations => Set<Reservation>();

    public DbSet<PostedReceipt> Receipts => Set<PostedReceipt>();

    public DbSet<PostedAdjustment> Adjustments => Set<PostedAdjustment>();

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

        modelBuilder.Entity<InventoryLedgerEntry>(entry =>
        {
            entry.ToTable("inventory_ledger_entries");
            entry.HasKey(e => e.Id);
            entry.HasIndex(e => new { e.TenantId, e.ItemId, e.WarehouseId });
            entry.HasOne<Warehouse>().WithMany().HasForeignKey(e => e.WarehouseId).OnDelete(DeleteBehavior.Restrict);
            entry.Property(e => e.EntryType).HasConversion<string>().HasMaxLength(20);
            entry.Property(e => e.Quantity).HasPrecision(18, 3);
            entry.Property(e => e.DocumentType).HasMaxLength(InventoryLedgerEntry.MaxDocumentTypeLength);
            entry.Property(e => e.DocumentNo).HasMaxLength(InventoryLedgerEntry.MaxDocumentNoLength);
            entry.Property(e => e.PostedBy).HasMaxLength(InventoryLedgerEntry.MaxPostedByLength);
        });

        modelBuilder.Entity<InventoryBalance>(balance =>
        {
            balance.ToTable("inventory_balances", table =>
            {
                table.HasCheckConstraint(InventoryBalance.OnHandNotNegativeConstraint, "on_hand >= 0");
                table.HasCheckConstraint(InventoryBalance.ReservedWithinOnHandConstraint, "reserved >= 0 AND reserved <= on_hand");
            });
            balance.HasKey(b => new { b.TenantId, b.ItemId, b.WarehouseId });
            balance.HasOne<Warehouse>().WithMany().HasForeignKey(b => b.WarehouseId).OnDelete(DeleteBehavior.Restrict);
            balance.Property(b => b.OnHand).HasPrecision(18, 3);
            balance.Property(b => b.Reserved).HasPrecision(18, 3);
            balance.Ignore(b => b.Available);
            balance.Property(b => b.Version).IsRowVersion();
        });

        modelBuilder.Entity<Reservation>(reservation =>
        {
            reservation.ToTable("reservations");
            reservation.HasKey(r => r.Id);
            reservation.HasIndex(r => new { r.TenantId, r.SalesOrderLineId }).IsUnique();
            reservation.HasOne<Warehouse>().WithMany().HasForeignKey(r => r.WarehouseId).OnDelete(DeleteBehavior.Restrict);
            reservation.Property(r => r.Quantity).HasPrecision(18, 3);
        });

        modelBuilder.Entity<PostedReceipt>(receipt =>
        {
            receipt.ToTable("posted_receipts");
            receipt.HasKey(r => r.Id);
            receipt.HasIndex(r => new { r.TenantId, r.No }).IsUnique();
            receipt.HasOne<Warehouse>().WithMany().HasForeignKey(r => r.WarehouseId).OnDelete(DeleteBehavior.Restrict);
            receipt.Property(r => r.No).HasMaxLength(InventoryLedgerEntry.MaxDocumentNoLength);
            receipt.Property(r => r.PostedBy).HasMaxLength(InventoryLedgerEntry.MaxPostedByLength);
            receipt.HasMany(r => r.Lines).WithOne().HasForeignKey(l => l.ReceiptId).OnDelete(DeleteBehavior.Restrict);
            receipt.Navigation(r => r.Lines).HasField("_lines");
        });

        modelBuilder.Entity<PostedReceiptLine>(line =>
        {
            line.ToTable("posted_receipt_lines");
            line.HasKey(l => l.Id);
            line.HasIndex(l => new { l.ReceiptId, l.LineNo }).IsUnique();
            line.Property(l => l.Sku).HasMaxLength(PostedReceiptLine.MaxSkuLength);
            line.Property(l => l.ItemName).HasMaxLength(PostedReceiptLine.MaxItemNameLength);
            line.Property(l => l.Quantity).HasPrecision(18, 3);
        });

        modelBuilder.Entity<PostedAdjustment>(adjustment =>
        {
            adjustment.ToTable("posted_adjustments");
            adjustment.HasKey(a => a.Id);
            adjustment.HasIndex(a => new { a.TenantId, a.No }).IsUnique();
            adjustment.HasOne<Warehouse>().WithMany().HasForeignKey(a => a.WarehouseId).OnDelete(DeleteBehavior.Restrict);
            adjustment.Property(a => a.No).HasMaxLength(InventoryLedgerEntry.MaxDocumentNoLength);
            adjustment.Property(a => a.Reason).HasMaxLength(PostedAdjustment.MaxReasonLength);
            adjustment.Property(a => a.PostedBy).HasMaxLength(InventoryLedgerEntry.MaxPostedByLength);
            adjustment.HasMany(a => a.Lines).WithOne().HasForeignKey(l => l.AdjustmentId).OnDelete(DeleteBehavior.Restrict);
            adjustment.Navigation(a => a.Lines).HasField("_lines");
        });

        modelBuilder.Entity<PostedAdjustmentLine>(line =>
        {
            line.ToTable("posted_adjustment_lines");
            line.HasKey(l => l.Id);
            line.HasIndex(l => new { l.AdjustmentId, l.LineNo }).IsUnique();
            line.Property(l => l.Sku).HasMaxLength(PostedReceiptLine.MaxSkuLength);
            line.Property(l => l.ItemName).HasMaxLength(PostedReceiptLine.MaxItemNameLength);
            line.Property(l => l.EntryType).HasConversion<string>().HasMaxLength(20);
            line.Property(l => l.Quantity).HasPrecision(18, 3);
            line.Ignore(l => l.SignedQuantity);
            line.Ignore(l => l.LedgerEntryType);
        });
    }
}

/// <summary>Lets <c>dotnet ef</c> create the context to generate migrations.</summary>
internal sealed class InventoryDbContextDesignTimeFactory : IDesignTimeDbContextFactory<InventoryDbContext>
{
    public InventoryDbContext CreateDbContext(string[] args) =>
        new(DesignTimeDbContextOptions.Create<InventoryDbContext>(), DesignTimeDbContextOptions.TenantContext);
}
