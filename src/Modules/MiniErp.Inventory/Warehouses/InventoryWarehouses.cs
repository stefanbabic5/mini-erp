using Microsoft.EntityFrameworkCore;
using MiniErp.Inventory.Contracts;
using MiniErp.Platform.Database;
using MiniErp.Platform.Security;

namespace MiniErp.Inventory.Warehouses;

/// <summary>Inventory's implementation of <see cref="IInventoryWarehouses"/>, on top of its own DbContext and tenant filter.</summary>
internal sealed class InventoryWarehouses(InventoryDbContext db, CrossModuleTransaction transaction, ITenantContext tenant) : IInventoryWarehouses
{
    public Task<InventoryWarehouse?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        ReadAsync(db.Warehouses.Where(warehouse => warehouse.Id == id), cancellationToken);

    public async Task<InventoryWarehouse?> FindAndLockAsync(Guid id, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        // Raw SQL for the row lock, with its own tenant condition: see CatalogItems.FindAndLockAsync.
        return await ReadAsync(
            db.Warehouses.FromSql($"SELECT *, xmin FROM inventory.warehouses WHERE tenant_id = {tenant.TenantId} AND id = {id} FOR SHARE"),
            cancellationToken);
    }

    private static Task<InventoryWarehouse?> ReadAsync(IQueryable<Warehouse> warehouses, CancellationToken cancellationToken) =>
        warehouses.AsNoTracking()
            .Select(warehouse => new InventoryWarehouse(warehouse.Id, warehouse.Code, warehouse.Name, warehouse.IsBlocked))
            .SingleOrDefaultAsync(cancellationToken);
}
