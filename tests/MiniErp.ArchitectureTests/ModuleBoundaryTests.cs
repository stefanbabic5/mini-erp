using System.Reflection;
using System.Runtime.CompilerServices;
using Shouldly;

namespace MiniErp.ArchitectureTests;

/// <summary>
/// Enforces the module boundaries from ADR-0001 on the compiled code, so a boundary
/// violation fails the build in CI instead of being caught (or missed) in review.
/// </summary>
public class ModuleBoundaryTests
{
    [Theory]
    [MemberData(nameof(Modules.Names), MemberType = typeof(Modules))]
    public void Module_does_not_depend_on_another_module(string moduleName)
    {
        var module = Modules.All[moduleName];
        var otherModuleNames = Modules.All
            .Where(entry => entry.Key != moduleName)
            .Select(entry => entry.Value.GetName().Name)
            .ToHashSet();

        var forbiddenReferences = ReferencedAssemblyNames(module)
            .Where(otherModuleNames.Contains)
            .ToList();

        forbiddenReferences.ShouldBeEmpty(
            $"the {moduleName} module must talk to other modules only through their public contracts (ADR-0001)");
    }

    [Fact]
    public void Platform_does_not_depend_on_any_module()
    {
        var moduleNames = Modules.All.Values
            .Select(assembly => assembly.GetName().Name)
            .ToHashSet();

        var forbiddenReferences = ReferencedAssemblyNames(Modules.Platform)
            .Where(moduleNames.Contains)
            .ToList();

        forbiddenReferences.ShouldBeEmpty("Platform is shared by every module, so it cannot depend on one");
    }

    [Fact]
    public void E_invoice_simulator_and_mini_erp_share_no_code()
    {
        ReferencedAssemblyNames(Modules.EInvoiceSimulator)
            .Where(name => name!.StartsWith("MiniErp.", StringComparison.Ordinal))
            .ShouldBeEmpty("the simulator stands in for an external system, known only over HTTP (ADR-0020)");

        Modules.All.Values.Concat(Modules.Contracts.Values).Append(Modules.Platform).Concat(Modules.Hosts)
            .SelectMany(ReferencedAssemblyNames)
            .ShouldNotContain(Modules.EInvoiceSimulator.GetName().Name);
    }

    [Fact]
    public void Demo_data_knows_mini_erp_only_over_http()
    {
        ReferencedAssemblyNames(Modules.DemoData)
            .Where(name => name!.StartsWith("MiniErp.", StringComparison.Ordinal))
            .ShouldBeEmpty("what it writes must pass the rules of the API, like the data of any other client");
    }

    [Fact]
    public void Web_knows_mini_erp_only_over_http()
    {
        ReferencedAssemblyNames(Modules.Web)
            .Where(name => name!.StartsWith("MiniErp.", StringComparison.Ordinal))
            .ShouldBeEmpty("it holds no business logic: the UI gets everything from the API (ADR-0033)");
    }

    [Theory]
    [MemberData(nameof(Modules.Names), MemberType = typeof(Modules))]
    public void Module_exposes_only_its_registration_class_and_migrations(string moduleName)
    {
        var module = Modules.All[moduleName];
        var registrationClass = $"MiniErp.{moduleName}.{moduleName}Module";

        // EF Core generates migration classes as public; they describe the module's own schema
        // and no other module can use them, so they are the one allowed exception.
        var migrationsNamespace = $"MiniErp.{moduleName}.Migrations";

        var unexpectedPublicTypes = module.GetExportedTypes()
            .Where(type => type.FullName != registrationClass)
            .Where(type => !IsInNamespace(type, migrationsNamespace))
            .Select(type => type.FullName)
            .ToList();

        // What other modules may use lives in a separate MiniErp.<Name>.Contracts project (ADR-0011).
        unexpectedPublicTypes.ShouldBeEmpty(
            $"everything in the {moduleName} module except {registrationClass} and its migrations must be internal");
    }

    [Theory]
    [MemberData(nameof(Modules.Names), MemberType = typeof(Modules))]
    public void Module_opens_its_internals_only_to_the_unit_tests(string moduleName)
    {
        Modules.All[moduleName].GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(attribute => attribute.AssemblyName)
            .Where(name => name != "MiniErp.UnitTests")
            .ShouldBeEmpty($"the integration tests know the {moduleName} module only through the API, and other modules through its contracts");
    }

    [Theory]
    [MemberData(nameof(Modules.ContractsNames), MemberType = typeof(Modules))]
    public void Contracts_project_depends_on_no_module_no_other_contracts_and_no_ef_core(string moduleName)
    {
        var contracts = Modules.Contracts[moduleName];
        var forbidden = Modules.All.Values.Append(Modules.Platform)
            .Concat(Modules.Contracts.Values.Where(other => other != contracts))
            .Select(assembly => assembly.GetName().Name)
            .ToHashSet();

        var references = ReferencedAssemblyNames(contracts).ToList();

        references.Where(forbidden.Contains).ShouldBeEmpty(
            $"MiniErp.{moduleName}.Contracts holds only interfaces and records that other modules use (ADR-0011)");
        references.ShouldNotContain(name => name != null && name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal),
            $"MiniErp.{moduleName}.Contracts must not expose EF Core (ADR-0011)");
    }

    [Theory]
    [MemberData(nameof(Modules.ContractsNames), MemberType = typeof(Modules))]
    public void Contracts_project_holds_only_public_interfaces_and_records(string moduleName)
    {
        var contracts = Modules.Contracts[moduleName];

        var otherTypes = contracts.GetExportedTypes()
            .Where(type => !type.IsInterface && !IsRecord(type))
            .Select(type => type.FullName)
            .ToList();

        otherTypes.ShouldBeEmpty($"MiniErp.{moduleName}.Contracts holds only interfaces and records, no logic (ADR-0011)");
    }

    // The C# compiler gives every record a compiler-generated EqualityContract property.
    private static bool IsRecord(Type type) =>
        type.GetProperty("EqualityContract", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance) is not null;

    private static bool IsInNamespace(Type type, string @namespace) =>
        type.Namespace == @namespace || type.Namespace?.StartsWith(@namespace + ".", StringComparison.Ordinal) == true;

    private static IEnumerable<string?> ReferencedAssemblyNames(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Select(reference => reference.Name);
}
