using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.Platform.Security;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// The role → permission matrix from specification §2, checked through the API's real
/// authorization policies. The expected table is written out here on purpose, independently
/// of RolePermissions, so a change to the matrix must change this test too.
/// </summary>
public class PermissionMatrixTests(ApiFactory api)
{
    public static TheoryData<string, string, bool> Matrix => new()
    {
        // role,        permission,                       allowed
        { "Admin",     Permissions.CatalogRead,           true },
        { "Admin",     Permissions.CatalogWrite,          true },
        { "Admin",     Permissions.CustomersRead,         true },
        { "Admin",     Permissions.CustomersWrite,        true },
        { "Admin",     Permissions.PaymentTermsWrite,     true },
        { "Admin",     Permissions.VatExemptionReasonsWrite, true },
        { "Admin",     Permissions.NumberSeriesManage,    true },
        { "Admin",     Permissions.CompanyRead,           true },
        { "Admin",     Permissions.CompanyManage,         true },
        { "Admin",     Permissions.OutboxManage,          true },
        { "Admin",     Permissions.AuditRead,             true },
        { "Admin",     Permissions.AuditManage,           true },
        { "Admin",     Permissions.WarehousesRead,        true },
        { "Admin",     Permissions.WarehousesWrite,       true },
        { "Admin",     Permissions.StockRead,             true },
        { "Admin",     Permissions.StockWrite,            true },
        { "Admin",     Permissions.OrdersRead,            true },
        { "Admin",     Permissions.OrdersWrite,           true },
        { "Admin",     Permissions.ShipmentsWrite,        true },
        { "Admin",     Permissions.InvoicesRead,          true },
        { "Admin",     Permissions.InvoicesWrite,         true },

        { "Sales",     Permissions.CatalogRead,           true },
        { "Sales",     Permissions.CatalogWrite,          false },
        { "Sales",     Permissions.CustomersRead,         true },
        { "Sales",     Permissions.CustomersWrite,        true },
        { "Sales",     Permissions.PaymentTermsWrite,     false },
        { "Sales",     Permissions.VatExemptionReasonsWrite, false },
        { "Sales",     Permissions.NumberSeriesManage,    false },
        { "Sales",     Permissions.CompanyRead,           true },
        { "Sales",     Permissions.CompanyManage,         false },
        { "Sales",     Permissions.OutboxManage,          false },
        { "Sales",     Permissions.AuditRead,             false },
        { "Sales",     Permissions.AuditManage,           false },
        { "Sales",     Permissions.WarehousesRead,        true },
        { "Sales",     Permissions.WarehousesWrite,       false },
        { "Sales",     Permissions.StockRead,             true },
        { "Sales",     Permissions.StockWrite,            false },
        { "Sales",     Permissions.OrdersRead,            true },
        { "Sales",     Permissions.OrdersWrite,           true },
        { "Sales",     Permissions.ShipmentsWrite,        false },
        { "Sales",     Permissions.InvoicesRead,          true },
        { "Sales",     Permissions.InvoicesWrite,         false },

        { "Warehouse", Permissions.CatalogRead,           true },
        { "Warehouse", Permissions.CatalogWrite,          true },
        { "Warehouse", Permissions.CustomersRead,         true },
        { "Warehouse", Permissions.CustomersWrite,        false },
        { "Warehouse", Permissions.PaymentTermsWrite,     false },
        { "Warehouse", Permissions.VatExemptionReasonsWrite, false },
        { "Warehouse", Permissions.NumberSeriesManage,    false },
        { "Warehouse", Permissions.CompanyRead,           true },
        { "Warehouse", Permissions.CompanyManage,         false },
        { "Warehouse", Permissions.OutboxManage,          false },
        { "Warehouse", Permissions.AuditRead,             false },
        { "Warehouse", Permissions.AuditManage,           false },
        { "Warehouse", Permissions.WarehousesRead,        true },
        { "Warehouse", Permissions.WarehousesWrite,       true },
        { "Warehouse", Permissions.StockRead,             true },
        { "Warehouse", Permissions.StockWrite,            true },
        { "Warehouse", Permissions.OrdersRead,            true },
        { "Warehouse", Permissions.OrdersWrite,           false },
        { "Warehouse", Permissions.ShipmentsWrite,        true },
        { "Warehouse", Permissions.InvoicesRead,          true },
        { "Warehouse", Permissions.InvoicesWrite,         false },

        { "Finance",   Permissions.CatalogRead,           true },
        { "Finance",   Permissions.CatalogWrite,          false },
        { "Finance",   Permissions.CustomersRead,         true },
        { "Finance",   Permissions.CustomersWrite,        false },
        { "Finance",   Permissions.PaymentTermsWrite,     true },
        { "Finance",   Permissions.VatExemptionReasonsWrite, true },
        { "Finance",   Permissions.NumberSeriesManage,    false },
        { "Finance",   Permissions.CompanyRead,           true },
        { "Finance",   Permissions.CompanyManage,         false },
        { "Finance",   Permissions.OutboxManage,          true },
        { "Finance",   Permissions.AuditRead,             true },
        { "Finance",   Permissions.AuditManage,           false },
        { "Finance",   Permissions.WarehousesRead,        true },
        { "Finance",   Permissions.WarehousesWrite,       false },
        { "Finance",   Permissions.StockRead,             true },
        { "Finance",   Permissions.StockWrite,            false },
        { "Finance",   Permissions.OrdersRead,            true },
        { "Finance",   Permissions.OrdersWrite,           false },
        { "Finance",   Permissions.ShipmentsWrite,        false },
        { "Finance",   Permissions.InvoicesRead,          true },
        { "Finance",   Permissions.InvoicesWrite,         true },
    };

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Role_grants_exactly_the_permissions_in_the_matrix(string role, string permission, bool allowed)
    {
        var authorization = api.Services.GetRequiredService<IAuthorizationService>();
        var user = TestTokens.Principal(TestTokens.TenantAlfa, role);

        var result = await authorization.AuthorizeAsync(user, permission);

        result.Succeeded.ShouldBe(allowed);
    }

    [Fact]
    public void Every_permission_is_in_the_matrix()
    {
        var covered = Matrix.Select(row => (string)row.Data.Item2).ToHashSet();

        covered.ShouldBe(Permissions.All, ignoreOrder: true);
    }

    [Fact]
    public async Task User_without_roles_gets_no_permission()
    {
        var authorization = api.Services.GetRequiredService<IAuthorizationService>();
        var user = TestTokens.Principal(TestTokens.TenantAlfa);

        foreach (var permission in Permissions.All)
        {
            (await authorization.AuthorizeAsync(user, permission)).Succeeded.ShouldBeFalse(permission);
        }
    }

    [Fact]
    public async Task Admin_without_tenant_gets_no_permission()
    {
        var authorization = api.Services.GetRequiredService<IAuthorizationService>();
        var user = TestTokens.Principal(tenantId: null, "Admin");

        foreach (var permission in Permissions.All)
        {
            (await authorization.AuthorizeAsync(user, permission)).Succeeded.ShouldBeFalse(permission);
        }
    }
}
