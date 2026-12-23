using Microsoft.EntityFrameworkCore;
using MiniErp.Inventory.Contracts;

namespace MiniErp.Inventory.Warehouses;

/// <summary>Inventory's implementation of <see cref="IInventoryWarehouses"/>, on top of its own DbContext and tenant filter.</summary>
internal sealed class InventoryWarehouses(InventoryDbContext db) : IInventoryWarehouses
{
    public Task<InventoryWarehouse?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Warehouses.AsNoTracking()
            .Where(warehouse => warehouse.Id == id)
            .Select(warehouse => new InventoryWarehouse(warehouse.Id, warehouse.Code, warehouse.Name, warehouse.IsBlocked))
            .SingleOrDefaultAsync(cancellationToken);
}
