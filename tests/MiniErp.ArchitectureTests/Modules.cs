using System.Reflection;
using MiniErp.Catalog;
using MiniErp.Catalog.Contracts;
using MiniErp.Inventory;
using MiniErp.Inventory.Contracts;
using MiniErp.Invoicing;
using MiniErp.Platform;
using MiniErp.Sales;
using MiniErp.Sales.Contracts;

namespace MiniErp.ArchitectureTests;

/// <summary>
/// The assemblies the architecture rules are checked against. A new module is added here
/// and gets every rule automatically.
/// </summary>
internal static class Modules
{
    public static readonly Assembly Platform = typeof(ModuleEndpoints).Assembly;

    public static readonly IReadOnlyDictionary<string, Assembly> All = new Dictionary<string, Assembly>
    {
        ["Catalog"] = typeof(CatalogModule).Assembly,
        ["Inventory"] = typeof(InventoryModule).Assembly,
        ["Sales"] = typeof(SalesModule).Assembly,
        ["Invoicing"] = typeof(InvoicingModule).Assembly,
    };

    /// <summary>
    /// The contracts projects (ADR-0011): what a module offers to other modules. A new
    /// contracts project is added here and gets every contracts rule automatically.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, Assembly> Contracts = new Dictionary<string, Assembly>
    {
        ["Catalog"] = typeof(ICatalogItems).Assembly,
        ["Inventory"] = typeof(IInventoryWarehouses).Assembly,
        ["Sales"] = typeof(ISalesOrderInvoicing).Assembly,
    };

    /// <summary>Module names in the shape xUnit needs for a <c>[Theory]</c>.</summary>
    public static TheoryData<string> Names => new(All.Keys);

    /// <summary>Names of the modules that have a contracts project.</summary>
    public static TheoryData<string> ContractsNames => new(Contracts.Keys);
}
