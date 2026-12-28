using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Inventory.Contracts;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Numbering;
using MiniErp.Platform.Security;
using MiniErp.Platform.Time;
using MiniErp.Sales.Payments;

namespace MiniErp.Sales.Orders;

/// <summary>
/// <c>/api/sales/orders</c>: creating, reading and dating sales orders. Every query goes through the tenant filter, so
/// another tenant's order is simply not found (404, BR-13).
/// </summary>
internal static class SalesOrderEndpoints
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;

    public static RouteGroupBuilder MapSalesOrderEndpoints(this RouteGroupBuilder sales)
    {
        var orders = sales.MapGroup("/orders");

        orders.MapGet("/", ListAsync)
            .RequireAuthorization(Permissions.OrdersRead)
            .WithName("ListSalesOrders")
            .WithSummary("Orders of the tenant, newest first. Pass the previous page's 'next' as 'after' for the next page.");

        orders.MapGet("/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.OrdersRead)
            .WithName("GetSalesOrder")
            .WithSummary("One order. The ETag header is needed to change it.");

        orders.MapPost("/", CreateAsync)
            .RequireAuthorization(Permissions.OrdersWrite)
            .WithName("CreateSalesOrder")
            .WithSummary("Creates a draft order for a customer and a warehouse; the number comes from the tenant's SO series. Without an order date it gets today's date in Belgrade.")
            .AcceptsIdempotencyKey();

        orders.MapPut("/{id:guid}", UpdateAsync)
            .RequireAuthorization(Permissions.OrdersWrite)
            .WithName("UpdateSalesOrder")
            .WithSummary("Changes the draft's order date. Requires If-Match with the order's ETag.");

        orders.MapPut("/{id:guid}/payment-terms", ChangePaymentTermsAsync)
            .RequireAuthorization(Permissions.OrdersWrite)
            .WithName("ChangeSalesOrderPaymentTerms")
            .WithSummary("Gives the order other payment terms, or none, for the invoices posted from now on. Allowed until the order is invoiced or cancelled. Requires If-Match with the order's ETag.");

        return sales;
    }

    /// <summary>
    /// Cursor paging: the cursor is the id of the last order the client has seen. Ids are UUIDv7,
    /// ordered by creation time, so "older than the cursor" is "id less than the cursor", and orders
    /// created while the client pages never shift the pages it has not read yet.
    /// </summary>
    private static async Task<Ok<SalesOrderPage>> ListAsync(
        SalesDbContext db,
        Guid? after,
        int? limit,
        CancellationToken cancellationToken)
    {
        var size = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

        var query = db.SalesOrders.AsNoTracking();
        if (after is { } cursor)
        {
            query = query.Where(order => order.Id.CompareTo(cursor) < 0);
        }

        // One more than the page size tells whether another page follows.
        var rows = await query
            .OrderByDescending(order => order.Id)
            .Take(size + 1)
            .ToListAsync(cancellationToken);

        var page = rows.Take(size).ToList();
        Guid? next = rows.Count > size ? page[^1].Id : null;
        return TypedResults.Ok(new SalesOrderPage(page.Select(SalesOrderSummary.From).ToList(), next));
    }

    private static async Task<Results<Ok<SalesOrderResponse>, NotFound>> GetAsync(
        Guid id,
        SalesDbContext db,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var order = await db.SalesOrders.AsNoTracking().Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
        if (order is null)
        {
            return TypedResults.NotFound();
        }

        ConcurrencyHeaders.SetETag(response, order.Version);
        return TypedResults.Ok(SalesOrderResponse.From(order));
    }

    private static async Task<Results<Created<SalesOrderResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        CreateSalesOrderRequest request,
        SalesDbContext db,
        IInventoryWarehouses warehouses,
        INumberSeriesService numberSeries,
        TimeProvider clock,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.CustomerId is null || request.CustomerId == Guid.Empty)
        {
            errors["customerId"] = ["Customer is required."];
        }

        if (request.WarehouseId is null || request.WarehouseId == Guid.Empty)
        {
            errors["warehouseId"] = ["Warehouse is required."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // An unknown id and another tenant's id give the same error (BR-13). The warehouse is
        // asked through Inventory's contract only (ADR-0011).
        var customer = await db.Customers.SingleOrDefaultAsync(c => c.Id == request.CustomerId, cancellationToken);
        var warehouse = await warehouses.FindAsync(request.WarehouseId!.Value, cancellationToken);
        if (customer is null)
        {
            errors["customerId"] = ["Customer not found."];
        }

        if (warehouse is null)
        {
            errors["warehouseId"] = ["Warehouse not found."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // Blocked is a state, not a bad request: the same request succeeds once unblocked.
        if (customer!.IsBlocked)
        {
            return Conflict("sales.customer_blocked", "The customer is blocked.", "A blocked customer gets no new orders (BR-11).");
        }

        if (!SerbianAddress.IsComplete(customer.PostalCode, customer.City))
        {
            return Conflict("sales.customer_incomplete", "The customer's address is incomplete.", "The customer has no postal code or city. Change the customer first, because the order copies them for its invoices (BR-22).");
        }

        if (warehouse!.IsBlocked)
        {
            return Conflict("inventory.warehouse_blocked", "The warehouse is blocked.", "A blocked warehouse takes no new sales orders (BR-17).");
        }

        var paymentTerms = customer.PaymentTermsId is { } paymentTermsId
            ? await db.PaymentTerms.SingleAsync(terms => terms.Id == paymentTermsId, cancellationToken)
            : null;

        // Taken in its own short transaction: if saving fails below, the number is skipped, which order
        // numbers allow (ADR-0009).
        var no = await numberSeries.NextAsync(NumberSeriesCodes.SalesOrder, cancellationToken);
        // Like Order Date from the work date in BC: today unless the user gives another date.
        var orderDate = request.OrderDate ?? BusinessCalendar.Today(clock);
        var order = new SalesOrder(no, customer, paymentTerms, warehouse.Id, orderDate);
        Created<SalesOrderResponse> created = null!;

        // One transaction for the order and the idempotency key (ADR-0015). It only inserts, so it never
        // meets a concurrent change and never runs twice.
        await transaction.RunAsync(async () =>
        {
            await transaction.JoinAsync(db, cancellationToken);
            db.SalesOrders.Add(order);
            await db.SaveChangesAsync(cancellationToken);

            ConcurrencyHeaders.SetETag(response, order.Version);
            created = TypedResults.Created($"/api/sales/orders/{order.Id}", SalesOrderResponse.From(order));
            await idempotentResponse.StoreAsync(created, cancellationToken);
            return true;
        }, cancellationToken);

        return created;
    }

    private static async Task<Results<Ok<SalesOrderResponse>, NotFound, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id,
        UpdateSalesOrderRequest request,
        SalesDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var order = await db.SalesOrders.Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
        if (order is null)
        {
            return TypedResults.NotFound();
        }

        if (SalesOrderProblems.CheckDraft(httpRequest, order) is { } problem)
        {
            return problem;
        }

        if (request.OrderDate is null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["orderDate"] = ["Order date is required."] });
        }

        order.ChangeOrderDate(request.OrderDate.Value);

        try
        {
            // EF Core adds "WHERE xmin = <version read above>" to the UPDATE, so a change made after
            // our read (even after the check above) makes this fail.
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        ConcurrencyHeaders.SetETag(response, order.Version);
        return TypedResults.Ok(SalesOrderResponse.From(order));
    }

    private static async Task<Results<Ok<SalesOrderResponse>, NotFound, ValidationProblem, ProblemHttpResult>> ChangePaymentTermsAsync(
        Guid id,
        ChangeSalesOrderPaymentTermsRequest request,
        SalesDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var order = await db.SalesOrders.Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
        if (order is null)
        {
            return TypedResults.NotFound();
        }

        if (SalesOrderProblems.CheckVersion(httpRequest, order) is { } problem)
        {
            return problem;
        }

        if (order.Status is SalesOrderStatus.Invoiced or SalesOrderStatus.Cancelled)
        {
            return SalesOrderProblems.Conflict("sales.order_finished", "The order is finished.", $"The order is {order.Status}, so no invoice will be posted for it (BR-07).");
        }

        if (!request.IsSent)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["paymentTermsId"] = ["Payment terms are required; send null for none."] });
        }

        PaymentTerms? paymentTerms = null;
        if (request.PaymentTermsId is { } paymentTermsId)
        {
            paymentTerms = await db.PaymentTerms.SingleOrDefaultAsync(terms => terms.Id == paymentTermsId, cancellationToken);
            if (paymentTerms is null)
            {
                return PaymentTermsProblems.NotFound();
            }
        }

        order.ChangePaymentTerms(paymentTerms);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        ConcurrencyHeaders.SetETag(response, order.Version);
        return TypedResults.Ok(SalesOrderResponse.From(order));
    }

    private static ProblemHttpResult Conflict(string code, string title, string detail) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: title,
            detail: $"{detail} Nothing was created.",
            extensions: new Dictionary<string, object?> { ["code"] = code });
}
