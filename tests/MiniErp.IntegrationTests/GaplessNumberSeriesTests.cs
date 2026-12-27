using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.Platform;
using MiniErp.Platform.Database;
using MiniErp.Platform.Numbering;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// The series for invoices (BR-09, ADR-0009): a number is taken in the transaction of the posting, so a
/// posting that is rolled back gives its number back, and each year of the document's date counts from 1.
/// </summary>
public class GaplessNumberSeriesTests(ApiFactory api)
{
    private static readonly DateOnly December2026 = new(2026, 12, 31);
    private static readonly DateOnly January2027 = new(2027, 1, 3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BR09_every_year_counts_from_one_and_an_earlier_year_goes_on_where_it_stopped()
    {
        var tenant = Guid.NewGuid();

        (await PostAsync(tenant, December2026)).ShouldBe("INV-26-00001");
        (await PostAsync(tenant, December2026)).ShouldBe("INV-26-00002");
        (await PostAsync(tenant, January2027)).ShouldBe("INV-27-00001");
        (await PostAsync(tenant, December2026)).ShouldBe("INV-26-00003");
        (await PostAsync(tenant, January2027)).ShouldBe("INV-27-00002");
    }

    [Fact]
    public async Task BR09_a_posting_that_is_rolled_back_gives_its_number_back()
    {
        var tenant = Guid.NewGuid();

        (await PostAsync(tenant, December2026, commit: false)).ShouldBe("INV-26-00001");
        (await PostAsync(tenant, December2026)).ShouldBe("INV-26-00001");
        (await PostAsync(tenant, December2026, commit: false)).ShouldBe("INV-26-00002");
        (await PostAsync(tenant, December2026)).ShouldBe("INV-26-00002");
    }

    [Fact]
    public async Task BR09_parallel_postings_of_which_some_fail_leave_no_gap_and_no_duplicate()
    {
        const int postings = 30;
        var tenant = Guid.NewGuid();

        // Each task is its own scope and connection, like simultaneous HTTP requests. Every third fails.
        var numbers = await Task.WhenAll(Enumerable.Range(0, postings).Select(async i =>
        {
            var commit = i % 3 != 0;
            var number = await PostAsync(tenant, December2026, commit);
            return commit ? number : null;
        }));

        numbers.OfType<string>().Order(StringComparer.Ordinal).ShouldBe(
            Enumerable.Range(1, 20).Select(n => $"INV-26-{n:D5}"));
    }

    [Fact]
    public async Task BR13_tenants_neither_share_a_counter_nor_wait_for_each_other()
    {
        var alfa = Guid.NewGuid();
        var beta = Guid.NewGuid();
        await PostAsync(alfa, December2026);

        await using var scope = TenantScope.For(api, alfa);
        await scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            (await scope.Get<IGaplessNumberSeries>().NextAsync(NumberSeriesCodes.Invoice, December2026, Ct)).ShouldBe("INV-26-00002");

            // Alfa's posting still holds its counter.
            (await Task.Run(() => PostAsync(beta, December2026), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBe("INV-26-00001");
            return true;
        }, Ct);
    }

    [Fact]
    public async Task BR13_a_new_year_never_takes_the_format_of_another_tenant()
    {
        // Years no other test uses, so alfa's row would be the closest one if the tenant were ignored.
        await using (var alfa = TenantScope.For(api, Guid.NewGuid()))
        {
            var db = alfa.Get<PlatformDbContext>();
            db.NumberSeries.Add(new NumberSeries(NumberSeriesCodes.Invoice, "ALFA-", 3, year: 2097));
            await db.SaveChangesAsync(Ct);
        }

        (await PostAsync(Guid.NewGuid(), new DateOnly(2098, 1, 1))).ShouldBe("INV-98-00001");
    }

    [Fact]
    public async Task A_new_year_keeps_the_format_of_the_year_before()
    {
        var tenant = Guid.NewGuid();
        await using (var scope = TenantScope.For(api, tenant))
        {
            var db = scope.Get<PlatformDbContext>();
            db.NumberSeries.Add(new NumberSeries(NumberSeriesCodes.Invoice, "F-", 3, year: 2026));
            await db.SaveChangesAsync(Ct);
        }

        (await PostAsync(tenant, December2026)).ShouldBe("F-26-001");
        (await PostAsync(tenant, January2027)).ShouldBe("F-27-001");
        (await PostAsync(tenant, new DateOnly(2025, 12, 31))).ShouldBe("INV-25-00001"); // no earlier year to follow
    }

    [Fact]
    public async Task A_gapless_number_outside_a_transaction_is_refused()
    {
        await using var scope = TenantScope.For(api, Guid.NewGuid());

        await Should.ThrowAsync<InvalidOperationException>(() =>
            scope.Get<IGaplessNumberSeries>().NextAsync(NumberSeriesCodes.Invoice, December2026, Ct));
    }

    [Fact]
    public async Task Neither_kind_of_series_hands_out_numbers_of_the_other()
    {
        await using var scope = TenantScope.For(api, Guid.NewGuid());

        await Should.ThrowAsync<ArgumentException>(() =>
            scope.Get<INumberSeriesService>().NextAsync(NumberSeriesCodes.Invoice, Ct));
        await Should.ThrowAsync<ArgumentException>(() => scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            await scope.Get<IGaplessNumberSeries>().NextAsync(NumberSeriesCodes.Customer, December2026, Ct);
            return true;
        }, Ct));
    }

    [Theory]
    [InlineData(1926)] // two digits of the year are in the number, so 1926 would repeat the numbers of 2026
    [InlineData(2126)]
    public async Task A_year_outside_this_century_is_refused(int year)
    {
        await using var scope = TenantScope.For(api, Guid.NewGuid());

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            await scope.Get<IGaplessNumberSeries>().NextAsync(NumberSeriesCodes.Invoice, new DateOnly(year, 12, 31), Ct);
            return true;
        }, Ct));
    }

    [Fact]
    public async Task The_migration_cannot_be_undone_while_there_are_yearly_counters()
    {
        // The old key has no room for the year: undoing it would lose the year and start numbers again.
        await using var database = await CreateDatabaseAsync("undo_yearly_number_series");
        await using var services = ApiFactory.CreateMigratorServices(database.ConnectionString);
        await using var scope = services.CreateAsyncScope();
        var migrator = scope.ServiceProvider.GetRequiredService<PlatformDbContext>().GetInfrastructure().GetRequiredService<IMigrator>();
        await migrator.MigrateAsync(cancellationToken: Ct);
        await ExecuteAsync(database, """
            INSERT INTO platform.number_series (tenant_id, code, year, prefix, digits, last_no, updated_at)
            VALUES (gen_random_uuid(), 'INV', 2026, 'INV-', 5, 41, now())
            """);

        var refused = await Should.ThrowAsync<PostgresException>(() => migrator.MigrateAsync("CompanyInformation", cancellationToken: Ct));
        refused.MessageText.ShouldContain("yearly number series");

        // A posting that is still running has the first number of the year: undoing waits for it, then refuses.
        await ExecuteAsync(database, "UPDATE platform.number_series SET last_no = 0");
        await using (var posting = await database.OpenConnectionAsync(Ct))
        await using (var transaction = await posting.BeginTransactionAsync(Ct))
        {
            await using var take = new NpgsqlCommand("UPDATE platform.number_series SET last_no = 1", posting, transaction);
            await take.ExecuteNonQueryAsync(Ct);
            var undo = migrator.MigrateAsync("CompanyInformation", cancellationToken: Ct);
            await using var waiting = database.CreateCommand($"SELECT count(*) FROM pg_stat_activity WHERE {posting.ProcessID} = ANY (pg_blocking_pids(pid))");
            while (!undo.IsCompleted && (long)(await waiting.ExecuteScalarAsync(Ct))! == 0)
            {
                await Task.Delay(20, Ct);
            }

            await transaction.CommitAsync(Ct);
            (await Should.ThrowAsync<PostgresException>(() => undo)).MessageText.ShouldContain("yearly number series");
        }

        // A year without numbers is only a format, which goes with the column.
        await ExecuteAsync(database, "UPDATE platform.number_series SET last_no = 0");
        await migrator.MigrateAsync("CompanyInformation", cancellationToken: Ct);
        await using var count = database.CreateCommand("SELECT count(*) FROM platform.number_series");
        (await count.ExecuteScalarAsync(Ct)).ShouldBe(0L);
    }

    [Fact]
    public async Task Counters_from_before_the_yearly_series_keep_counting_after_the_migration()
    {
        await using var database = await CreateDatabaseAsync("yearly_number_series");
        await using var services = ApiFactory.CreateMigratorServices(database.ConnectionString);
        await using var scope = services.CreateAsyncScope();
        var migrator = scope.ServiceProvider.GetRequiredService<PlatformDbContext>().GetInfrastructure().GetRequiredService<IMigrator>();
        await migrator.MigrateAsync("CompanyInformation", cancellationToken: Ct);
        await ExecuteAsync(database, """
            INSERT INTO platform.number_series (tenant_id, code, prefix, digits, last_no, updated_at)
            VALUES (gen_random_uuid(), 'CUST', 'K-', 4, 41, now()), (gen_random_uuid(), 'CUST', 'CUST-', 5, 7, now())
            """);

        await migrator.MigrateAsync(cancellationToken: Ct);

        await using var command = database.CreateCommand(
            "SELECT string_agg(concat_ws(' ', code, year, prefix, digits, last_no), ', ' ORDER BY last_no) FROM platform.number_series");
        (await command.ExecuteScalarAsync(Ct)).ShouldBe("CUST 0 CUST- 5 7, CUST 0 K- 4 41");
    }

    /// <summary>Takes a number in its own transaction, as posting an invoice will, and commits or rolls back.</summary>
    private async Task<string> PostAsync(Guid tenant, DateOnly date, bool commit = true)
    {
        await using var scope = TenantScope.For(api, tenant);
        var number = string.Empty;
        var outcome = await scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            number = await scope.Get<IGaplessNumberSeries>().NextAsync(NumberSeriesCodes.Invoice, date, Ct);
            return commit;
        }, Ct);
        outcome.ShouldBe(commit ? CrossModuleOutcome.Committed : CrossModuleOutcome.Refused);
        return number;
    }

    private async Task<NpgsqlDataSource> CreateDatabaseAsync(string name)
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await ExecuteAsync(owner, $"CREATE DATABASE {name}");
        // Not pooled, so nothing stays open when the test ends.
        return NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(api.OwnerConnectionString) { Database = name, Pooling = false, PersistSecurityInfo = true }.ConnectionString);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource database, string sql)
    {
        await using var command = database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
