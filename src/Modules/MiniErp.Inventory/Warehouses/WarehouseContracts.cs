namespace MiniErp.Inventory.Warehouses;

// Request and response shapes of /api/inventory/warehouses. Nullable request fields let validation
// report a missing value as a field error instead of a deserialisation failure.

internal sealed record CreateWarehouseRequest(string? Code, string? Name);

// The code is fixed once created (it is not part of an update).
internal sealed record UpdateWarehouseRequest(string? Name);

internal sealed record WarehouseResponse(
    Guid Id, string Code, string Name, bool IsBlocked, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static WarehouseResponse From(Warehouse warehouse) => new(
        warehouse.Id,
        warehouse.Code,
        warehouse.Name,
        warehouse.IsBlocked,
        warehouse.CreatedAt,
        warehouse.UpdatedAt);
}

internal sealed record WarehousePage(IReadOnlyList<WarehouseResponse> Warehouses, int Skip, int Take, int Total);
