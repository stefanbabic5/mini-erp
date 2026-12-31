using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.IntegrationTests.Catalog;
using MiniErp.IntegrationTests.Inventory;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests.Sales;

/// <summary>
/// <c>/api/sales/orders/{id}/lines</c>: lines of a draft order. A line copies the item's data when it
/// is added (BR-08), the price can be agreed per order, and the order's stored amounts are
/// calculated from its lines, with VAT per rate (BR-10). One ETag covers the whole order. Every test uses fresh tenants.
/// </summary>
public class SalesOrderLineTests(ApiFactory api)
{
    private const string OrdersUrl = "/api/sales/orders";
    private const string ItemsUrl = "/api/catalog/items";

    private readonly StockTestData _stock = new(api);

    internal sealed record Line(
        Guid Id,
        int LineNo,
        Guid ItemId,
        string Sku,
        string ItemName,
        decimal Quantity,
        decimal UnitPrice,
        string VatRate,
        decimal VatPercent,
        decimal NetAmount,
        decimal VatAmount,
        decimal GrossAmount);

    internal sealed record Order(Guid Id, decimal NetAmount, decimal VatAmount, decimal GrossAmount, Line[] Lines);

    internal sealed record OrderSummary(Guid Id, decimal NetAmount, decimal VatAmount, decimal GrossAmount);

    internal sealed record OrderPage(OrderSummary[] Orders);

    private sealed record IdOnly(Guid Id);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Adding_a_line_copies_the_item_and_calculates_the_amounts()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag) = await CreateOrderAsync(tenant);
        var itemId = await CreateItemAsync(tenant, "CHAIR", "Chair", 99.99m, "Reduced");
        using var sales = api.CreateClientFor(tenant, "Sales");

        var response = await AddLineAsync(sales, orderId, etag, new { itemId, quantity = 2.5m });

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        response.Headers.Location!.ToString().ShouldBe($"{OrdersUrl}/{orderId}");
        response.Headers.ETag!.Tag.ShouldNotBe(etag);
        var order = await ReadAsync(response);
        var line = order.Lines.ShouldHaveSingleItem();

        // 2.5 x 99.99 = 249.975 -> 249.98; 10% of that = 24.998 -> 25.00.
        line.ShouldBe(new Line(
            line.Id, 1, itemId, "CHAIR", "Chair", 2.5m, 99.99m, "Reduced", 10m, 249.98m, 25.00m, 274.98m));
        (order.NetAmount, order.VatAmount, order.GrossAmount).ShouldBe((249.98m, 25.00m, 274.98m));

        // Reading it back gives the same order under the same ETag.
        var read = await sales.GetAsync($"{OrdersUrl}/{orderId}", Ct);
        read.Headers.ETag.ShouldBe(response.Headers.ETag);
        (await ReadAsync(read)).Lines.ShouldBe(order.Lines);
    }

    [Fact]
    public async Task A_price_agreed_with_the_customer_replaces_the_items_price()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag) = await CreateOrderAsync(tenant);
        var itemId = await CreateItemAsync(tenant, "CHAIR", "Chair", 100m, "Standard");
        using var sales = api.CreateClientFor(tenant, "Sales");

        var order = await ReadAsync(await AddLineAsync(sales, orderId, etag, new { itemId, quantity = 10m, unitPrice = 80m }));

        order.Lines.ShouldHaveSingleItem().UnitPrice.ShouldBe(80m);
        (order.NetAmount, order.VatAmount, order.GrossAmount).ShouldBe((800m, 160m, 960m));
    }

    [Fact]
    public async Task BR10_vat_of_an_order_is_calculated_from_the_sum_of_its_lines_not_line_by_line()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag) = await CreateOrderAsync(tenant);
        using var sales = api.CreateClientFor(tenant, "Sales");

        // VAT of one line: 20% of 0.03 = 0.006 -> 0.01. VAT of the order: 20% of 0.09 = 0.018 -> 0.02, not 0.03.
        for (var i = 1; i <= 3; i++)
        {
            var itemId = await CreateItemAsync(tenant, $"SMALL-{i}", "Small", 0.03m, "Standard");
            etag = (await AddLineAsync(sales, orderId, etag, new { itemId, quantity = 1m })).Headers.ETag!.Tag;
        }

        var order = await GetAsync(sales, orderId);
        order.Lines.Select(line => line.LineNo).ShouldBe([1, 2, 3]);
        (order.NetAmount, order.VatAmount, order.GrossAmount).ShouldBe((0.09m, 0.02m, 0.11m));
        order.Lines.ShouldAllBe(line => line.VatAmount == 0.01m);
        ShouldAddUp(order);

        // The list shows the stored amounts.
        var page = await sales.GetFromJsonAsync<OrderPage>(OrdersUrl, Ct);
        page!.Orders.ShouldHaveSingleItem().ShouldBe(new OrderSummary(orderId, 0.09m, 0.02m, 0.11m));
    }

    [Fact]
    public async Task BR10_every_vat_rate_is_rounded_on_its_own_also_after_a_change_and_a_removal()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag) = await CreateOrderAsync(tenant);
        using var sales = api.CreateClientFor(tenant, "Sales");
        foreach (var (sku, price, rate) in new[]
        {
            ("S-1", 0.13m, "Standard"), ("R-1", 0.02m, "Reduced"), ("S-2", 0.13m, "Standard"), ("R-2", 0.02m, "Reduced"), ("E-1", 5m, "Exempt"),
        })
        {
            var itemId = await CreateItemAsync(tenant, sku, sku, price, rate);
            etag = (await AddLineAsync(sales, orderId, etag, new { itemId, quantity = 1m })).Headers.ETag!.Tag;
        }

        // 20% of 0.26 = 0.052 -> 0.05; 10% of 0.04 = 0.004 -> 0.00. Line by line, or both rates together, it would be 0.06.
        var order = await GetAsync(sales, orderId);
        (order.NetAmount, order.VatAmount, order.GrossAmount).ShouldBe((5.30m, 0.05m, 5.35m));

        // 20% of 0.16 = 0.032 -> 0.03; line by line, or both rates together, 0.04.
        var changed = await ChangeLineAsync(sales, orderId, order.Lines[0].Id, etag, new { quantity = 1m, unitPrice = 0.03m });
        order = await ReadAsync(changed);
        (order.NetAmount, order.VatAmount, order.GrossAmount).ShouldBe((5.20m, 0.03m, 5.23m));

        // Without the exempt line the VAT stays 0.03; line by line it would be 0.04.
        order = await ReadAsync(await RemoveLineAsync(sales, orderId, order.Lines[4].Id, changed.Headers.ETag!.Tag));
        (order.NetAmount, order.VatAmount, order.GrossAmount).ShouldBe((0.20m, 0.03m, 0.23m));
        ShouldAddUp(order);
    }

    [Fact]
    public async Task An_order_that_is_too_large_only_because_of_its_vat_answers_400()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag) = await CreateOrderAsync(tenant);
        using var sales = api.CreateClientFor(tenant, "Sales");
        var large = await CreateItemAsync(tenant, "LARGE", "Large", 1m, "Exempt");
        var first = await CreateItemAsync(tenant, "FIRST", "First", 0.02m, "Standard");
        var second = await CreateItemAsync(tenant, "SECOND", "Second", 0.02m, "Standard");
        var added = await AddLineAsync(sales, orderId, etag, new { itemId = large, quantity = 1m, unitPrice = 9_999_999_999_999_999.95m });
        added.StatusCode.ShouldBe(HttpStatusCode.Created);
        added = await AddLineAsync(sales, orderId, added.Headers.ETag!.Tag, new { itemId = first, quantity = 1m });
        added.StatusCode.ShouldBe(HttpStatusCode.Created);

        // Each small line alone has VAT 0.004 -> 0.00, which would just fit; together 0.008 -> 0.01 does not.
        await ShouldBeValidationErrorAsync(
            await AddLineAsync(sales, orderId, added.Headers.ETag!.Tag, new { itemId = second, quantity = 1m }), "quantity");

        (await GetAsync(sales, orderId)).Lines.Length.ShouldBe(2);
    }

    [Fact]
    public async Task BR10_half_a_para_is_rounded_away_from_zero()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag) = await CreateOrderAsync(tenant);
        var itemId = await CreateItemAsync(tenant, "HALF", "Half", 0.25m, "Reduced");
        using var sales = api.CreateClientFor(tenant, "Sales");

        // Net 0.5 x 0.25 = 0.125 -> 0.13 (to even: 0.12); VAT 0.013 -> 0.01.
        var order = await ReadAsync(await AddLineAsync(sales, orderId, etag, new { itemId, quantity = 0.5m }));

        (order.NetAmount, order.VatAmount, order.GrossAmount).ShouldBe((0.13m, 0.01m, 0.14m));
    }

    public static TheoryData<string, object> InvalidLines => new()
    {
        { "itemId", new { quantity = 1m } },
        { "itemId", new { itemId = Guid.Empty, quantity = 1m } },
        { "itemId", new { itemId = Guid.NewGuid(), quantity = 1m } }, // unknown item
        { "quantity", new { itemId = Guid.NewGuid() } },
        { "quantity", new { itemId = Guid.NewGuid(), quantity = 0m } },
        { "quantity", new { itemId = Guid.NewGuid(), quantity = -1m } },
        { "quantity", new { itemId = Guid.NewGuid(), quantity = 1.0001m } },
        { "quantity", new { itemId = Guid.NewGuid(), quantity = 1_000_000_000_000_000m } },
        { "unitPrice", new { itemId = Guid.NewGuid(), quantity = 1m, unitPrice = -0.01m } },
        { "unitPrice", new { itemId = Guid.NewGuid(), quantity = 1m, unitPrice = 1.001m } },
        { "unitPrice", new { itemId = Guid.NewGuid(), quantity = 1m, unitPrice = 10_000_000_000_000_000m } },
    };

    [Theory]
    [MemberData(nameof(InvalidLines))]
    public async Task Invalid_line_answers_400_naming_the_field(string field, object body)
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag) = await CreateOrderAsync(tenant);
        using var sales = api.CreateClientFor(tenant, "Sales");

        await ShouldBeValidationErrorAsync(await AddLineAsync(sales, orderId, etag, body), field);
    }

    [Fact]
    public async Task Amounts_too_large_to_store_answer_400_and_change_nothing()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag) = await CreateOrderAsync(tenant);
        var first = await CreateItemAsync(tenant, "BIG-1", "Big", 9_000_000_000_000_000m, "Exempt");
        var second = await CreateItemAsync(tenant, "BIG-2", "Big", 9_000_000_000_000_000m, "Exempt");
        var withVat = await CreateItemAsync(tenant, "BIG-3", "Big", 9_000_000_000_000_000m, "Standard");
        using var sales = api.CreateClientFor(tenant, "Sales");

        // One line alone: beyond even the decimal type, and too large only once VAT is added.
        await ShouldBeValidationErrorAsync(
            await AddLineAsync(sales, orderId, etag, new { itemId = first, quantity = 999_999_999_999_999m }), "quantity");
        await ShouldBeValidationErrorAsync(
            await AddLineAsync(sales, orderId, etag, new { itemId = withVat, quantity = 1m }), "quantity");

        // Two lines that fit, whose total does not.
        etag = (await AddLineAsync(sales, orderId, etag, new { itemId = first, quantity = 1m })).Headers.ETag!.Tag;
        await ShouldBeValidationErrorAsync(
            await AddLineAsync(sales, orderId, etag, new { itemId = second, quantity = 1m }), "quantity");

        (await GetAsync(sales, orderId)).GrossAmount.ShouldBe(9_000_000_000_000_000m);
    }

    [Fact]
    public async Task BR11_a_blocked_item_cannot_be_added_until_it_is_unblocked()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag) = await CreateOrderAsync(tenant);
        var itemId = await CreateItemAsync(tenant, "CHAIR", "Chair", 100m, "Standard");
        using var admin = api.CreateClientFor(tenant, "Admin");
        (await admin.PostAsync($"{ItemsUrl}/{itemId}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await ShouldBeConflictAsync(
            await AddLineAsync(admin, orderId, etag, new { itemId, quantity = 1m }), "catalog.item_blocked");
        (await GetAsync(admin, orderId)).Lines.ShouldBeEmpty();

        (await admin.PostAsync($"{ItemsUrl}/{itemId}/unblock", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await AddLineAsync(admin, orderId, etag, new { itemId, quantity = 1m })).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task BR18_an_item_already_on_the_order_answers_409_and_changes_nothing()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag) = await CreateOrderAsync(tenant);
        var itemId = await CreateItemAsync(tenant, "CHAIR", "Chair", 100m, "Standard");
        using var sales = api.CreateClientFor(tenant, "Sales");
        etag = (await AddLineAsync(sales, orderId, etag, new { itemId, quantity = 1m })).Headers.ETag!.Tag;

        await ShouldBeConflictAsync(
            await AddLineAsync(sales, orderId, etag, new { itemId, quantity = 5m, unitPrice = 80m }), "sales.item_already_on_order");

        (await GetAsync(sales, orderId)).Lines.ShouldHaveSingleItem().Quantity.ShouldBe(1m);
    }

    [Fact]
    public async Task BR18_the_database_refuses_a_second_line_for_the_same_item()
    {
        var tenant = Guid.NewGuid();
        var (_, _, lines) = await CreateOrderWithLinesAsync(tenant, 100m);

        // Past the API: a copy of the line with its own id and line number, for the same item.
        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        await using var command = new NpgsqlCommand("""
            INSERT INTO sales.sales_order_lines
                (id, tenant_id, order_id, line_no, item_id, sku, item_name, quantity, unit_price,
                 vat_rate, vat_percent, net_amount, vat_amount, gross_amount)
            SELECT gen_random_uuid(), tenant_id, order_id, line_no + 1, item_id, sku, item_name, quantity, unit_price,
                   vat_rate, vat_percent, net_amount, vat_amount, gross_amount
            FROM sales.sales_order_lines
            WHERE id = @line AND tenant_id = @tenant
            """, connection);
        command.Parameters.AddWithValue("line", lines[0].Id);
        command.Parameters.AddWithValue("tenant", tenant);

        var exception = await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
        exception.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        exception.ConstraintName.ShouldBe("ix_sales_order_lines_order_id_item_id");
    }

    [Fact]
    public async Task An_order_takes_at_most_100_lines()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag) = await CreateOrderAsync(tenant);
        var items = await Task.WhenAll(Enumerable.Range(1, 101).Select(i => CreateItemAsync(tenant, $"I-{i}", "Item", 1m, "Standard")));
        using var sales = api.CreateClientFor(tenant, "Sales");
        foreach (var itemId in items.Take(100))
        {
            etag = (await AddLineAsync(sales, orderId, etag, new { itemId, quantity = 1m })).Headers.ETag!.Tag;
        }

        await ShouldBeConflictAsync(
            await AddLineAsync(sales, orderId, etag, new { itemId = items[100], quantity = 1m }), "sales.too_many_lines");
    }

    [Fact]
    public async Task Adding_a_line_with_a_stale_etag_answers_412_and_without_one_428()
    {
        var tenant = Guid.NewGuid();
        var (orderId, staleETag) = await CreateOrderAsync(tenant);
        var first = await CreateItemAsync(tenant, "FIRST", "First", 1m, "Standard");
        var second = await CreateItemAsync(tenant, "SECOND", "Second", 1m, "Standard");
        using var sales = api.CreateClientFor(tenant, "Sales");
        (await AddLineAsync(sales, orderId, staleETag, new { itemId = first, quantity = 1m })).StatusCode.ShouldBe(HttpStatusCode.Created);

        (await AddLineAsync(sales, orderId, staleETag, new { itemId = second, quantity = 1m })).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await AddLineAsync(sales, orderId, null, new { itemId = second, quantity = 1m })).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);

        (await GetAsync(sales, orderId)).Lines.ShouldHaveSingleItem().Sku.ShouldBe("FIRST");
    }

    [Fact]
    public async Task Parallel_lines_under_one_etag_let_exactly_one_through()
    {
        const int requests = 20;
        var tenant = Guid.NewGuid();
        var (orderId, etag) = await CreateOrderAsync(tenant);
        var items = await Task.WhenAll(Enumerable.Range(1, requests).Select(i => CreateItemAsync(tenant, $"I-{i}", "Item", 1m, "Exempt")));

        var statuses = await Task.WhenAll(items.Select(async itemId =>
        {
            using var sales = api.CreateClientFor(tenant, "Sales");
            return (await AddLineAsync(sales, orderId, etag, new { itemId, quantity = 1m })).StatusCode;
        }));

        statuses.Count(status => status == HttpStatusCode.Created).ShouldBe(1);
        statuses.Count(status => status == HttpStatusCode.PreconditionFailed).ShouldBe(requests - 1);
        using var reader = api.CreateClientFor(tenant, "Sales");
        var order = await GetAsync(reader, orderId);
        order.Lines.ShouldHaveSingleItem();
        ShouldAddUp(order);
    }

    [Fact]
    public async Task Changing_a_line_changes_its_amounts_the_orders_amounts_and_the_etag()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag, lines) = await CreateOrderWithLinesAsync(tenant, 100m, 50m);
        using var sales = api.CreateClientFor(tenant, "Sales");

        var response = await ChangeLineAsync(sales, orderId, lines[0].Id, etag, new { quantity = 3m, unitPrice = 90m });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.ShouldNotBe(etag);
        var order = await ReadAsync(response);
        order.Lines.ShouldBe(
        [
            lines[0] with { Quantity = 3m, UnitPrice = 90m, NetAmount = 270m, VatAmount = 54m, GrossAmount = 324m },
            lines[1],
        ]);
        (order.NetAmount, order.VatAmount, order.GrossAmount).ShouldBe((320m, 64m, 384m));
        ShouldAddUp(order);
        (await GetAsync(sales, orderId)).Lines.ShouldBe(order.Lines);
    }

    [Fact]
    public async Task Removing_a_line_lowers_the_amounts_and_keeps_the_other_line_numbers()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag, lines) = await CreateOrderWithLinesAsync(tenant, 100m, 50m, 10m);
        using var sales = api.CreateClientFor(tenant, "Sales");

        var response = await RemoveLineAsync(sales, orderId, lines[1].Id, etag);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.ShouldNotBe(etag);
        var order = await ReadAsync(response);
        order.Lines.ShouldBe([lines[0], lines[2]]);
        (order.NetAmount, order.VatAmount, order.GrossAmount).ShouldBe((110m, 22m, 132m));
        (await GetAsync(sales, orderId)).Lines.ShouldBe(order.Lines);

        // The removed item can be added again; it goes after the last line.
        var again = await ReadAsync(
            await AddLineAsync(sales, orderId, response.Headers.ETag!.Tag, new { itemId = lines[1].ItemId, quantity = 1m }));
        again.Lines.Select(line => line.LineNo).ShouldBe([1, 3, 4]);
        ShouldAddUp(again);
    }

    public static TheoryData<string, object> InvalidChanges => new()
    {
        { "quantity", new { unitPrice = 1m } },
        { "quantity", new { quantity = 0m, unitPrice = 1m } },
        { "quantity", new { quantity = 1.0001m, unitPrice = 1m } },
        { "quantity", new { quantity = 999_999_999_999_999m, unitPrice = 1_000m } }, // amount too large
        { "unitPrice", new { quantity = 1m } },
        { "unitPrice", new { quantity = 1m, unitPrice = -1m } },
        { "unitPrice", new { quantity = 1m, unitPrice = 1.001m } },
    };

    [Theory]
    [MemberData(nameof(InvalidChanges))]
    public async Task Invalid_change_answers_400_naming_the_field(string field, object body)
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag, lines) = await CreateOrderWithLinesAsync(tenant, 100m);
        using var sales = api.CreateClientFor(tenant, "Sales");

        await ShouldBeValidationErrorAsync(await ChangeLineAsync(sales, orderId, lines[0].Id, etag, body), field);

        (await GetAsync(sales, orderId)).Lines.ShouldBe(lines);
    }

    [Fact]
    public async Task A_change_that_makes_the_orders_total_too_large_answers_400_and_changes_nothing()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag, lines) = await CreateOrderWithLinesAsync(tenant, 6_000_000_000_000_000m, 1m);
        using var sales = api.CreateClientFor(tenant, "Sales");

        // Each line fits on its own (7.2 with VAT); the two together do not.
        await ShouldBeValidationErrorAsync(
            await ChangeLineAsync(sales, orderId, lines[1].Id, etag, new { quantity = 1m, unitPrice = 6_000_000_000_000_000m }), "quantity");

        (await GetAsync(sales, orderId)).Lines.ShouldBe(lines);
    }

    [Fact]
    public async Task A_lines_old_amount_does_not_count_when_the_new_one_is_checked()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag, lines) = await CreateOrderWithLinesAsync(tenant, 6_000_000_000_000_000m);
        using var sales = api.CreateClientFor(tenant, "Sales");

        // 7.2 with VAT now, 8.4 after the change: each fits, their sum would not.
        var response = await ChangeLineAsync(
            sales, orderId, lines[0].Id, etag, new { quantity = 1m, unitPrice = 7_000_000_000_000_000m });

        (await ReadAsync(response)).GrossAmount.ShouldBe(8_400_000_000_000_000m);
    }

    [Fact]
    public async Task Changing_or_removing_a_line_with_a_stale_etag_answers_412_and_without_one_428()
    {
        var tenant = Guid.NewGuid();
        var (orderId, staleETag, lines) = await CreateOrderWithLinesAsync(tenant, 100m, 50m);
        using var sales = api.CreateClientFor(tenant, "Sales");
        (await ChangeLineAsync(sales, orderId, lines[0].Id, staleETag, new { quantity = 2m, unitPrice = 100m }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        // The other line was not touched, but the ETag covers the whole order.
        var change = new { quantity = 9m, unitPrice = 9m };
        (await ChangeLineAsync(sales, orderId, lines[1].Id, staleETag, change)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await ChangeLineAsync(sales, orderId, lines[1].Id, null, change)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        (await RemoveLineAsync(sales, orderId, lines[1].Id, staleETag)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await RemoveLineAsync(sales, orderId, lines[1].Id, null)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);

        var order = await GetAsync(sales, orderId);
        order.Lines[0].Quantity.ShouldBe(2m);
        order.Lines[1].ShouldBe(lines[1]);
    }

    [Fact]
    public async Task A_change_that_leaves_every_value_the_same_still_gives_a_new_etag()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag, lines) = await CreateOrderWithLinesAsync(tenant, 100m);
        using var sales = api.CreateClientFor(tenant, "Sales");

        var response = await ChangeLineAsync(sales, orderId, lines[0].Id, etag, new { quantity = 1m, unitPrice = 100m });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.ShouldNotBe(etag);
    }

    /// <summary>
    /// Every operation on an order takes the order's row first and its lines after it, like a shipment does. If
    /// a line were taken first, a line change and a shipment could each hold what the other waits for (a deadlock).
    /// </summary>
    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task A_line_change_waits_for_the_order_before_it_touches_the_line(string method)
    {
        var orders = new SalesOrderTestData(api);
        var company = await orders.CreateCompanyAsync();
        var bolt = await orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, _) = await orders.CreateOrderAsync(company, (bolt, 1m));
        var order = await orders.ReadOrderAsync(company, orderId);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");

        await using var other = await orders.OpenTransactionAsync(
            "SELECT 1 FROM sales.sales_orders WHERE id = @id AND tenant_id = @tenant FOR UPDATE", orderId, company.Tenant);
        var change = SalesOrderTestData.SendAsync(
            admin, new HttpMethod(method), $"{OrdersUrl}/{orderId}/lines/{order.Lines[0].Id}", order.ETag,
            method == "PUT" ? new { quantity = 2m, unitPrice = 1m } : null);
        (await orders.WaitUntilBlockedByAsync(other.Connection.ProcessID, change)).ShouldNotBeNull("the change should be waiting for the order");

        // NOWAIT fails at once when the waiting change already holds the line.
        await Should.NotThrowAsync(() => SalesOrderTestData.ExecuteAsync(
            other, "SELECT 1 FROM sales.sales_order_lines WHERE id = @id AND tenant_id = @tenant FOR UPDATE NOWAIT", order.Lines[0].Id, company.Tenant));

        await other.RollbackAsync(TestContext.Current.CancellationToken);
        (await change).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Parallel_changes_of_different_lines_under_one_etag_let_exactly_one_through()
    {
        const int requests = 10;
        var tenant = Guid.NewGuid();
        var (orderId, etag, lines) = await CreateOrderWithLinesAsync(tenant, Enumerable.Repeat(10m, requests).ToArray());

        // Half of them change a line, half remove one.
        var statuses = await Task.WhenAll(lines.Select(async (line, i) =>
        {
            using var sales = api.CreateClientFor(tenant, "Sales");
            var response = i % 2 == 0
                ? await ChangeLineAsync(sales, orderId, line.Id, etag, new { quantity = 5m, unitPrice = 10m })
                : await RemoveLineAsync(sales, orderId, line.Id, etag);
            return response.StatusCode;
        }));

        statuses.Count(status => status == HttpStatusCode.OK).ShouldBe(1);
        statuses.Count(status => status == HttpStatusCode.PreconditionFailed).ShouldBe(requests - 1);
        using var reader = api.CreateClientFor(tenant, "Sales");
        ShouldAddUp(await GetAsync(reader, orderId));
    }

    [Fact]
    public async Task A_line_that_is_not_on_the_order_answers_404()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag, _) = await CreateOrderWithLinesAsync(tenant, 100m);
        using var sales = api.CreateClientFor(tenant, "Sales");

        (await ChangeLineAsync(sales, orderId, Guid.NewGuid(), etag, new { quantity = 1m, unitPrice = 1m })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await RemoveLineAsync(sales, orderId, Guid.NewGuid(), etag)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task BR08_a_line_keeps_the_items_name_price_and_vat_after_the_item_changes()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag, lines) = await CreateOrderWithLinesAsync(tenant, 100m);
        using var admin = api.CreateClientFor(tenant, "Admin");
        var itemUrl = $"{ItemsUrl}/{lines[0].ItemId}";
        var itemETag = (await admin.GetAsync(itemUrl, Ct)).Headers.ETag!.Tag;
        (await SendAsync(admin, HttpMethod.Put, itemUrl, itemETag, new { name = "Renamed", unitPrice = 500m, vatRate = "Reduced", unitOfMeasureId = await UnitOfMeasureTests.PieceAsync(admin) }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        (await GetAsync(admin, orderId)).Lines.ShouldBe(lines);

        // A new quantity does not fetch the item again either.
        var order = await ReadAsync(await ChangeLineAsync(admin, orderId, lines[0].Id, etag, new { quantity = 2m, unitPrice = 100m }));
        order.Lines.ShouldBe([lines[0] with { Quantity = 2m, NetAmount = 200m, VatAmount = 40m, GrossAmount = 240m }]);
    }

    [Fact]
    public async Task BR11_a_line_whose_item_was_blocked_later_can_still_be_changed_and_removed()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag, lines) = await CreateOrderWithLinesAsync(tenant, 100m);
        using var admin = api.CreateClientFor(tenant, "Admin");
        (await admin.PostAsync($"{ItemsUrl}/{lines[0].ItemId}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var changed = await ChangeLineAsync(admin, orderId, lines[0].Id, etag, new { quantity = 2m, unitPrice = 100m });
        changed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await RemoveLineAsync(admin, orderId, lines[0].Id, changed.Headers.ETag!.Tag)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Roles_without_orders_write_cannot_change_lines(string role)
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag, lines) = await CreateOrderWithLinesAsync(tenant, 100m);
        using var client = api.CreateClientFor(tenant, role);

        (await AddLineAsync(client, orderId, etag, new { itemId = lines[0].ItemId, quantity = 1m })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ChangeLineAsync(client, orderId, lines[0].Id, etag, new { quantity = 1m, unitPrice = 1m })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await RemoveLineAsync(client, orderId, lines[0].Id, etag)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await GetAsync(client, orderId)).Lines.ShouldBe(lines);
    }

    [Fact]
    public async Task BR13_another_tenants_lines_are_not_found_on_any_endpoint()
    {
        var owner = Guid.NewGuid();
        var (orderId, etag, lines) = await CreateOrderWithLinesAsync(owner, 100m);
        var intruderTenant = Guid.NewGuid();
        var (intrudersOrderId, intrudersETag) = await CreateOrderAsync(intruderTenant);
        var intrudersItemId = await CreateItemAsync(intruderTenant, "OWN", "Own", 1m, "Standard");
        using var intruder = api.CreateClientFor(intruderTenant, "Admin");

        (await AddLineAsync(intruder, orderId, etag, new { itemId = intrudersItemId, quantity = 1m })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ChangeLineAsync(intruder, orderId, lines[0].Id, etag, new { quantity = 1m, unitPrice = 1m })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await RemoveLineAsync(intruder, orderId, lines[0].Id, etag)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // The owner's line through the intruder's own order.
        (await ChangeLineAsync(intruder, intrudersOrderId, lines[0].Id, intrudersETag, new { quantity = 1m, unitPrice = 1m })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await RemoveLineAsync(intruder, intrudersOrderId, lines[0].Id, intrudersETag)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // The owner's item in the body: the same answer as an unknown item.
        await ShouldBeValidationErrorAsync(
            await AddLineAsync(intruder, intrudersOrderId, intrudersETag, new { itemId = lines[0].ItemId, quantity = 1m }), "itemId");

        using var ownerClient = api.CreateClientFor(owner, "Admin");
        (await GetAsync(ownerClient, orderId)).Lines.ShouldBe(lines);
    }

    [Fact]
    public async Task Changing_the_order_date_keeps_the_lines_in_the_answer()
    {
        var tenant = Guid.NewGuid();
        var (orderId, etag, lines) = await CreateOrderWithLinesAsync(tenant, 100m);
        using var sales = api.CreateClientFor(tenant, "Sales");

        var response = await SendAsync(sales, HttpMethod.Put, $"{OrdersUrl}/{orderId}", etag, new { orderDate = "2027-01-15" });

        (await ReadAsync(response)).Lines.ShouldBe(lines);
    }

    private static async Task ShouldBeValidationErrorAsync(HttpResponseMessage response, string field)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue($"expected an error for '{field}'");
    }

    private static async Task ShouldBeConflictAsync(HttpResponseMessage response, string code)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe(code);
    }

    private static void ShouldAddUp(Order order)
    {
        order.NetAmount.ShouldBe(order.Lines.Sum(line => line.NetAmount));
        order.VatAmount.ShouldBe(order.Lines
            .GroupBy(line => line.VatPercent)
            .Sum(rate => decimal.Round(rate.Sum(line => line.NetAmount) * rate.Key / 100m, 2, MidpointRounding.AwayFromZero)));
        order.GrossAmount.ShouldBe(order.NetAmount + order.VatAmount);
    }

    private async Task<(Guid Id, string ETag)> CreateOrderAsync(Guid tenant)
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var customer = await admin.PostAsJsonAsync(
            "/api/sales/customers",
            new { name = "Alfa d.o.o.", taxId = "100002887", registrationNo = "07023014", address = "Bulevar 1", postalCode = "11000", city = "Beograd" },
            Ct);
        customer.StatusCode.ShouldBe(HttpStatusCode.Created);
        var customerId = (await customer.Content.ReadFromJsonAsync<IdOnly>(Ct))!.Id;
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");

        var order = await admin.PostAsJsonAsync(OrdersUrl, new { customerId, warehouseId, orderDate = "2026-12-25" }, Ct);
        order.StatusCode.ShouldBe(HttpStatusCode.Created);
        return ((await order.Content.ReadFromJsonAsync<IdOnly>(Ct))!.Id, order.Headers.ETag!.Tag);
    }

    private async Task<Guid> CreateItemAsync(Guid tenant, string sku, string name, decimal unitPrice, string vatRate)
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        Guid? vatExemptionReasonId = vatRate == "Exempt" ? await VatExemptionReasonTests.CreateReasonAsync(admin, $"PDV-RS-{sku}") : null;
        var response = await admin.PostAsJsonAsync(ItemsUrl, new { sku, name, unitPrice, vatRate, vatExemptionReasonId, unitOfMeasureId = await UnitOfMeasureTests.PieceAsync(admin) }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<IdOnly>(Ct))!.Id;
    }

    /// <summary>An order with one line per price: quantity 1, standard VAT.</summary>
    private async Task<(Guid Id, string ETag, Line[] Lines)> CreateOrderWithLinesAsync(Guid tenant, params decimal[] prices)
    {
        var (orderId, etag) = await CreateOrderAsync(tenant);
        using var admin = api.CreateClientFor(tenant, "Admin");
        for (var i = 0; i < prices.Length; i++)
        {
            var itemId = await CreateItemAsync(tenant, $"ITEM-{i + 1}", $"Item {i + 1}", prices[i], "Standard");
            etag = (await AddLineAsync(admin, orderId, etag, new { itemId, quantity = 1m })).Headers.ETag!.Tag;
        }

        return (orderId, etag, (await GetAsync(admin, orderId)).Lines);
    }

    private static Task<HttpResponseMessage> ChangeLineAsync(HttpClient client, Guid orderId, Guid lineId, string? etag, object body) =>
        SendAsync(client, HttpMethod.Put, $"{OrdersUrl}/{orderId}/lines/{lineId}", etag, body);

    private static Task<HttpResponseMessage> RemoveLineAsync(HttpClient client, Guid orderId, Guid lineId, string? etag) =>
        SendAsync(client, HttpMethod.Delete, $"{OrdersUrl}/{orderId}/lines/{lineId}", etag, null);

    private static Task<HttpResponseMessage> AddLineAsync(HttpClient client, Guid orderId, string? etag, object body) =>
        SendAsync(client, HttpMethod.Post, $"{OrdersUrl}/{orderId}/lines", etag, body);

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, string? etag, object? body)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (etag is not null)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue(etag));
        }

        return client.SendAsync(request, Ct);
    }

    private static async Task<Order> GetAsync(HttpClient client, Guid orderId) =>
        (await client.GetFromJsonAsync<Order>($"{OrdersUrl}/{orderId}", Ct))!;

    private static async Task<Order> ReadAsync(HttpResponseMessage response)
    {
        response.IsSuccessStatusCode.ShouldBeTrue($"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<Order>(Ct))!;
    }
}
