namespace MiniErp.Platform.Security;

/// <summary>
/// The role → permission matrix (specification §2). The only place that decides who may do what.
/// </summary>
public static class RolePermissions
{
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Matrix =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            [Roles.Admin] = Permissions.All.ToHashSet(),
            [Roles.Sales] = new HashSet<string>
            {
                Permissions.CatalogRead,
                Permissions.CustomersRead,
                Permissions.CustomersWrite,
                Permissions.CompanyRead,
                Permissions.WarehousesRead,
                Permissions.StockRead,
                Permissions.OrdersRead,
                Permissions.InvoicesRead,
                Permissions.OrdersWrite,
            },
            [Roles.Warehouse] = new HashSet<string>
            {
                Permissions.CatalogRead,
                Permissions.CatalogWrite,
                Permissions.CustomersRead,
                Permissions.CompanyRead,
                Permissions.WarehousesRead,
                Permissions.WarehousesWrite,
                Permissions.StockRead,
                Permissions.StockWrite,
                Permissions.OrdersRead,
                Permissions.InvoicesRead,
                Permissions.ShipmentsWrite,
            },
            [Roles.Finance] = new HashSet<string>
            {
                Permissions.CatalogRead,
                Permissions.VatExemptionReasonsWrite,
                Permissions.CustomersRead,
                Permissions.PaymentTermsWrite,
                Permissions.CompanyRead,
                Permissions.WarehousesRead,
                Permissions.StockRead,
                Permissions.OrdersRead,
                Permissions.InvoicesRead,
                Permissions.InvoicesWrite,
                Permissions.OutboxManage,
                Permissions.AuditRead,
            },
        };

    /// <summary>All permissions granted by the given roles. Unknown roles grant nothing.</summary>
    public static IReadOnlySet<string> For(IEnumerable<string> roles)
    {
        var permissions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in roles)
        {
            if (Matrix.TryGetValue(role, out var granted))
            {
                permissions.UnionWith(granted);
            }
        }

        return permissions;
    }
}
