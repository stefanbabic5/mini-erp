using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.Catalog.Contracts;
using MiniErp.Inventory.Contracts;
using MiniErp.Platform;
using MiniErp.Platform.Database;
using MiniErp.Platform.Numbering;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// One database transaction across two modules' DbContexts (ADR-0013). The two here are Platform
/// (a number series) and Inventory (a warehouse, written with SQL because the module's types are
/// internal). Every test uses a fresh tenant.
/// </summary>
public class CrossModuleTransactionTests(ApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Changes_of_both_modules_are_committed()
    {
        var tenant = Guid.NewGuid();
        await using var scope = TenantScope.For(api, tenant);

        var outcome = await scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            await WriteBothAsync(scope, tenant);
            return true;
        }, Ct);

        outcome.ShouldBe(CrossModuleOutcome.Committed);
        (await CountAsync(tenant)).ShouldBe((1, 1));
    }

    [Fact]
    public async Task Nothing_is_visible_to_others_before_the_commit()
    {
        var tenant = Guid.NewGuid();
        await using var scope = TenantScope.For(api, tenant);

        await scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            await WriteBothAsync(scope, tenant);
            (await CountAsync(tenant)).ShouldBe((0, 0));
            return true;
        }, Ct);
    }

    [Fact]
    public async Task When_the_second_module_fails_neither_change_is_kept()
    {
        var tenant = Guid.NewGuid();
        await using var scope = TenantScope.For(api, tenant);

        // The second warehouse has the code of the first: the database refuses it.
        var error = await Should.ThrowAsync<PostgresException>(() => scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            await WriteBothAsync(scope, tenant);
            await InsertWarehouseAsync(scope, tenant);
            return true;
        }, Ct));

        error.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        (await CountAsync(tenant)).ShouldBe((0, 0));
    }

    [Fact]
    public async Task When_the_unit_of_work_refuses_neither_change_is_kept()
    {
        var tenant = Guid.NewGuid();
        await using var scope = TenantScope.For(api, tenant);

        var outcome = await scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            await WriteBothAsync(scope, tenant);
            return false;
        }, Ct);

        outcome.ShouldBe(CrossModuleOutcome.Refused);
        (await CountAsync(tenant)).ShouldBe((0, 0));
    }

    [Fact]
    public async Task After_a_conflict_the_whole_unit_of_work_runs_again_from_a_clean_state()
    {
        var tenant = Guid.NewGuid();
        await using var scope = TenantScope.For(api, tenant);
        var platform = scope.Get<PlatformDbContext>();
        var attempts = 0;

        var outcome = await scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            attempts++;
            platform.ChangeTracker.Entries().ShouldBeEmpty();
            await WriteBothAsync(scope, tenant);
            return attempts < 3 ? throw new DbUpdateConcurrencyException() : true;
        }, Ct);

        // Had an attempt left anything behind, the next one would break the unique keys.
        outcome.ShouldBe(CrossModuleOutcome.Committed);
        attempts.ShouldBe(3);
        (await CountAsync(tenant)).ShouldBe((1, 1));
    }

    [Fact]
    public async Task When_every_attempt_conflicts_it_gives_up_and_keeps_nothing()
    {
        var tenant = Guid.NewGuid();
        await using var scope = TenantScope.For(api, tenant);
        var attempts = 0;

        var outcome = await scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            attempts++;
            await WriteBothAsync(scope, tenant);
            throw new DbUpdateConcurrencyException();
        }, Ct);

        outcome.ShouldBe(CrossModuleOutcome.Conflict);
        attempts.ShouldBe(ConcurrencyRetry.MaxAttempts);
        (await CountAsync(tenant)).ShouldBe((0, 0));
    }

    [Fact]
    public async Task Afterwards_a_context_works_on_its_own_connection_again()
    {
        var tenant = Guid.NewGuid();
        await using var scope = TenantScope.For(api, tenant);
        var platform = scope.Get<PlatformDbContext>();
        await scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            await WriteBothAsync(scope, tenant);
            return true;
        }, Ct);

        platform.Database.CurrentTransaction.ShouldBeNull();
        platform.NumberSeries.Add(new NumberSeries("LATER", "L-", 5));
        await platform.SaveChangesAsync(Ct);

        (await CountAsync(tenant)).ShouldBe((2, 1));
    }

    [Fact]
    public async Task A_context_cannot_join_outside_a_running_unit_of_work()
    {
        await using var scope = TenantScope.For(api, Guid.NewGuid());

        await Should.ThrowAsync<InvalidOperationException>(
            () => scope.Get<CrossModuleTransaction>().JoinAsync(scope.Get<PlatformDbContext>(), Ct));
    }

    [Fact]
    public async Task Contract_methods_that_need_the_transaction_refuse_to_run_outside_one()
    {
        await using var scope = TenantScope.For(api, Guid.NewGuid());
        var id = Guid.NewGuid();

        Func<Task>[] calls =
        [
            () => scope.Get<IStockReservations>().ReserveAsync(id, [new StockReservationLine(id, id, 1m)], Ct),
            () => scope.Get<IStockReservations>().RemoveAsync([id], Ct),
            // No lines: a line without a reservation would throw the same exception for another reason.
            () => scope.Get<IStockShipments>().PostAsync(new StockShipment("SHIP-X", DateTimeOffset.UtcNow, "test", []), Ct),
            () => scope.Get<IInventoryWarehouses>().FindAndLockAsync(id, Ct),
            () => scope.Get<ICatalogItems>().FindAndLockAsync([id], Ct),
            () => scope.Get<ICatalogItems>().FixUnitsOfMeasureAsync([id], Ct),
        ];

        foreach (var call in calls)
        {
            await Should.ThrowAsync<InvalidOperationException>(call);
        }
    }

    [Fact]
    public async Task A_unit_of_work_cannot_start_another_one()
    {
        await using var scope = TenantScope.For(api, Guid.NewGuid());
        var transaction = scope.Get<CrossModuleTransaction>();

        await Should.ThrowAsync<InvalidOperationException>(() => transaction.RunAsync(async () =>
        {
            await transaction.RunAsync(() => Task.FromResult(true), Ct);
            return true;
        }, Ct));
    }

    private static async Task WriteBothAsync(TenantScope scope, Guid tenant)
    {
        var platform = scope.Get<PlatformDbContext>();
        await scope.Get<CrossModuleTransaction>().JoinAsync(platform, Ct);
        platform.NumberSeries.Add(new NumberSeries("TEST", "T-", 5));
        await platform.SaveChangesAsync(Ct);

        await InsertWarehouseAsync(scope, tenant);
    }

    // Raw SQL bypasses the tenant interceptor, so the statement sets the tenant itself (ADR-0003).
    private static async Task InsertWarehouseAsync(TenantScope scope, Guid tenant)
    {
        var inventory = InventoryContext(scope);
        await scope.Get<CrossModuleTransaction>().JoinAsync(inventory, Ct);
        await inventory.Database.ExecuteSqlAsync($"""
            INSERT INTO inventory.warehouses (id, tenant_id, code, name, is_blocked, created_at, updated_at)
            VALUES ({Guid.NewGuid()}, {tenant}, 'MAIN', 'Main', false, now(), now())
            """, Ct);
    }

    private static ModuleDbContext InventoryContext(TenantScope scope)
    {
        var type = scope.Get<ModuleDbContextRegistry>().ContextTypes.Single(t => t.Name == "InventoryDbContext");
        return (ModuleDbContext)scope.Services.GetRequiredService(type);
    }

    /// <summary>What another connection sees: rows of the tenant in each module.</summary>
    private async Task<(long Series, long Warehouses)> CountAsync(Guid tenant)
    {
        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM platform.number_series WHERE tenant_id = @tenant),
                   (SELECT count(*) FROM inventory.warehouses WHERE tenant_id = @tenant)
            """, connection);
        command.Parameters.AddWithValue("tenant", tenant);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }
}
