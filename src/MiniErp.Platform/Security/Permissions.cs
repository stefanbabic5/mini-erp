namespace MiniErp.Platform.Security;

/// <summary>
/// What a user may do. Endpoints require a permission, never a role, so changing who may do
/// what is a change to <see cref="RolePermissions"/> alone. Each permission is also the name of
/// an authorization policy: <c>.RequireAuthorization(Permissions.CatalogWrite)</c>.
/// </summary>
public static class Permissions
{
    public const string CatalogRead = "catalog.read";
    public const string CatalogWrite = "catalog.write";
    public const string VatExemptionReasonsWrite = "catalog.vat-exemption-reasons.write";
    public const string CustomersRead = "sales.customers.read";
    public const string CustomersWrite = "sales.customers.write";
    public const string PaymentTermsWrite = "sales.payment-terms.write";
    public const string NumberSeriesManage = "platform.number-series.manage";
    public const string CompanyRead = "platform.company.read";
    public const string CompanyManage = "platform.company.manage";
    public const string OutboxManage = "platform.outbox.manage";
    public const string AuditRead = "platform.audit.read";
    public const string AuditManage = "platform.audit.manage";
    public const string WarehousesRead = "inventory.warehouses.read";
    public const string WarehousesWrite = "inventory.warehouses.write";
    public const string StockRead = "inventory.stock.read";
    public const string StockWrite = "inventory.stock.write";
    public const string OrdersRead = "sales.orders.read";
    public const string OrdersWrite = "sales.orders.write";
    public const string ShipmentsWrite = "sales.shipments.write";
    public const string InvoicesRead = "invoicing.invoices.read";
    public const string InvoicesWrite = "invoicing.invoices.write";

    public static readonly IReadOnlyList<string> All =
    [
        CatalogRead,
        CatalogWrite,
        VatExemptionReasonsWrite,
        CustomersRead,
        CustomersWrite,
        PaymentTermsWrite,
        NumberSeriesManage,
        CompanyRead,
        CompanyManage,
        OutboxManage,
        AuditRead,
        AuditManage,
        WarehousesRead,
        WarehousesWrite,
        StockRead,
        StockWrite,
        OrdersRead,
        OrdersWrite,
        ShipmentsWrite,
        InvoicesRead,
        InvoicesWrite,
    ];
}
