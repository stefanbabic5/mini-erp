using MiniErp.Catalog.Contracts;
using MiniErp.Platform.Companies;
using MiniErp.Sales.Customers;
using MiniErp.Sales.Orders;
using Shouldly;

namespace MiniErp.UnitTests.Sales;

/// <summary>
/// The status that follows from what was shipped, closed and invoiced (specification §5). Whether an action is
/// allowed in a status is decided by the endpoints and proven by the integration tests.
/// </summary>
public class SalesOrderStatusTests
{
    [Fact]
    public void A_draft_is_released_and_reopened()
    {
        var order = NewOrder(5);
        order.Status.ShouldBe(SalesOrderStatus.Draft);

        order.Release();
        order.Status.ShouldBe(SalesOrderStatus.Released);

        order.Reopen();
        order.Status.ShouldBe(SalesOrderStatus.Draft);
    }

    [Fact]
    public void A_cancelled_order_has_nothing_outstanding()
    {
        var order = ReleasedOrder(5, 3);

        order.Cancel();

        order.Status.ShouldBe(SalesOrderStatus.Cancelled);
        order.Lines.ShouldAllBe(line => line.QuantityOutstanding == 0 && line.QuantityClosed == line.Quantity);
    }

    [Fact]
    public void BR16_an_order_is_shipped_only_when_no_line_is_outstanding()
    {
        var order = ReleasedOrder(5, 3);

        Ship(order, 5);
        order.Status.ShouldBe(SalesOrderStatus.PartiallyShipped);

        Ship(order, 0, 2);
        order.Status.ShouldBe(SalesOrderStatus.PartiallyShipped);

        Ship(order, 0, 1);
        order.Status.ShouldBe(SalesOrderStatus.Shipped);
    }

    [Fact]
    public void BR16_closing_the_remainder_makes_the_order_shipped()
    {
        var order = ReleasedOrder(5);
        Ship(order, 2);

        order.CloseRemainder();

        order.Status.ShouldBe(SalesOrderStatus.Shipped);
        order.Lines[0].QuantityClosed.ShouldBe(3);
    }

    [Fact]
    public void BR16_closing_the_remainder_of_an_order_with_everything_shipped_invoiced_finishes_it()
    {
        var order = ReleasedOrder(5);
        Ship(order, 2);
        order.Invoice(Quantities(order, 2));
        order.Status.ShouldBe(SalesOrderStatus.PartiallyShipped);

        order.CloseRemainder();

        order.Status.ShouldBe(SalesOrderStatus.Invoiced);
    }

    [Fact]
    public void An_order_is_invoiced_only_when_everything_shipped_of_every_line_is()
    {
        var order = ReleasedOrder(5, 3);
        Ship(order, 5, 3);

        order.Invoice(Quantities(order, 5));
        order.Status.ShouldBe(SalesOrderStatus.Shipped);

        order.Invoice(Quantities(order, 0, 3));
        order.Status.ShouldBe(SalesOrderStatus.Invoiced);
    }

    [Fact]
    public void BR31_a_credited_quantity_makes_a_finished_order_shipped_again()
    {
        var order = ReleasedOrder(5);
        Ship(order, 5);
        order.Invoice(Quantities(order, 5));

        order.Credit(Quantities(order, 1));

        order.Status.ShouldBe(SalesOrderStatus.Shipped);
        order.Lines[0].QuantityToInvoice.ShouldBe(1);
    }

    [Fact]
    public void BR31_a_credited_quantity_of_a_partially_shipped_order_changes_no_status()
    {
        var order = ReleasedOrder(5);
        Ship(order, 2);
        order.Invoice(Quantities(order, 2));

        order.Credit(Quantities(order, 2));

        order.Status.ShouldBe(SalesOrderStatus.PartiallyShipped);
    }

    [Fact]
    public void BR35_goods_that_come_back_wait_for_an_open_order_again()
    {
        var order = ReleasedOrder(5);
        Ship(order, 5);

        order.Reverse(Quantities(order, 2));
        order.Status.ShouldBe(SalesOrderStatus.PartiallyShipped);
        order.Lines[0].QuantityOutstanding.ShouldBe(2);

        order.Reverse(Quantities(order, 3));
        order.Status.ShouldBe(SalesOrderStatus.Released);
        order.Lines[0].QuantityOutstanding.ShouldBe(5);
    }

    [Fact]
    public void BR35_goods_that_come_back_after_a_closed_remainder_are_closed_too()
    {
        var order = ReleasedOrder(5);
        Ship(order, 3);
        order.CloseRemainder();

        order.Reverse(Quantities(order, 1));
        order.Status.ShouldBe(SalesOrderStatus.Shipped);
        order.Lines[0].QuantityOutstanding.ShouldBe(0);

        order.Reverse(Quantities(order, 2));
        order.Status.ShouldBe(SalesOrderStatus.Cancelled);
        order.Lines[0].QuantityClosed.ShouldBe(5);
    }

    [Fact]
    public void BR35_an_order_with_one_line_back_and_another_delivered_stays_partially_shipped()
    {
        var order = ReleasedOrder(5, 3);
        Ship(order, 5, 3);

        order.Reverse(Quantities(order, 5));

        order.Status.ShouldBe(SalesOrderStatus.PartiallyShipped);
    }

    [Fact]
    public void BR35_a_closed_remainder_counts_for_a_line_that_was_shipped_whole_too()
    {
        var order = ReleasedOrder(6, 2);
        Ship(order, 4, 2);
        order.CloseRemainder();

        order.Reverse(Quantities(order, 0, 2));

        order.Status.ShouldBe(SalesOrderStatus.Shipped);
        order.Lines[1].QuantityOutstanding.ShouldBe(0);
        order.Lines[1].QuantityClosed.ShouldBe(2);
    }

    [Fact]
    public void BR35_a_reversal_of_what_was_not_invoiced_can_finish_a_closed_order()
    {
        var order = ReleasedOrder(5);
        Ship(order, 3);
        order.Invoice(Quantities(order, 2));
        order.CloseRemainder();
        order.Status.ShouldBe(SalesOrderStatus.Shipped);

        order.Reverse(Quantities(order, 1));

        order.Status.ShouldBe(SalesOrderStatus.Invoiced);
    }

    private static SalesOrder NewOrder(params decimal[] quantities)
    {
        var address = new SerbianAddress("Knez Mihailova 1", "11000", "Beograd");
        var customer = new Customer("CUST-00001", new CustomerDetails("Kupac", "123456788", "12345678", address, null, null, null));
        var order = new SalesOrder("SO-00001", customer, null, Guid.NewGuid(), new DateOnly(2026, 1, 15));
        foreach (var quantity in quantities)
        {
            var item = new CatalogItem(Guid.NewGuid(), "SKU", "Item", false, 100m, "Standard", 20m, null, null);
            order.TryAddLine(item, quantity, item.UnitPrice).ShouldBeTrue();
        }

        return order;
    }

    private static SalesOrder ReleasedOrder(params decimal[] quantities)
    {
        var order = NewOrder(quantities);
        order.Release();
        return order;
    }

    private static void Ship(SalesOrder order, params decimal[] quantities) =>
        order.Ship(Quantities(order, quantities), "SHIP-00001", DateTimeOffset.UnixEpoch, "alfa.warehouse");

    /// <summary>One quantity for each line in turn; a line with 0 is left out.</summary>
    private static Dictionary<Guid, decimal> Quantities(SalesOrder order, params decimal[] quantities) =>
        order.Lines.Zip(quantities).Where(pair => pair.Second > 0).ToDictionary(pair => pair.First.Id, pair => pair.Second);
}
