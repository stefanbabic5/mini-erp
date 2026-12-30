using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Invoicing.EInvoicing;
using MiniErp.Invoicing.Invoices.Pdf;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Numbering;
using MiniErp.Platform.Outbox;
using MiniErp.Platform.Security;
using MiniErp.Platform.Time;
using MiniErp.Sales.Contracts;

namespace MiniErp.Invoicing.Invoices;

/// <summary>
/// <c>POST /api/sales/orders/{id}/invoices</c> posts an invoice for what was shipped of an order and
/// <c>GET /api/invoicing/invoices/{id}</c> reads one, also as a PDF (<c>/pdf</c>). Posting changes the order, takes a number without gaps
/// and writes the invoice, so it runs in one transaction across Sales, Platform and Invoicing (ADR-0013).
/// </summary>
internal static class InvoiceEndpoints
{
    /// <summary>The invoice belongs to this module; only its address is under the order it is made from.</summary>
    public static void MapPostInvoice(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/api/sales/orders/{id:guid}/invoices", PostAsync)
            .WithTags(InvoicingModule.Name)
            .RequireAuthorization(Permissions.InvoicesWrite)
            .WithName("PostInvoice")
            .WithSummary("Invoices the listed quantities of what was shipped of an order. Requires If-Match with the order's ETag.")
            .AcceptsIdempotencyKey();

    public static RouteGroupBuilder MapInvoiceEndpoints(this RouteGroupBuilder invoicing)
    {
        invoicing.MapGet("/invoices/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.InvoicesRead)
            .WithName("GetInvoice")
            .WithSummary("One posted invoice with its lines, the shipments they charge and the VAT per rate.");

        invoicing.MapGet("/invoices/{id:guid}/pdf", GetPdfAsync)
            .RequireAuthorization(Permissions.InvoicesRead)
            .Produces(StatusCodes.Status200OK, contentType: "application/pdf")
            .WithName("GetInvoicePdf")
            .WithSummary("The printed invoice as a PDF, made from the posted invoice on every request.");

        return invoicing;
    }

    private static async Task<Results<Ok<InvoiceResponse>, NotFound>> GetAsync(
        Guid id,
        InvoicingDbContext db,
        CancellationToken cancellationToken)
    {
        var invoice = await FindAsync(db, id, cancellationToken);
        return invoice is null ? TypedResults.NotFound() : TypedResults.Ok(InvoiceResponse.From(invoice));
    }

    private static async Task<Results<FileContentHttpResult, NotFound>> GetPdfAsync(
        Guid id,
        InvoicingDbContext db,
        IOwnCompany ownCompany,
        InvoicePdf pdf,
        CancellationToken cancellationToken)
    {
        var invoice = await FindAsync(db, id, cancellationToken);
        if (invoice is null)
        {
            return TypedResults.NotFound();
        }

        var logo = await ownCompany.FindLogoAsync(cancellationToken);
        var bankAccount = await ownCompany.FindMainBankAccountAsync(cancellationToken);

        // The prefix of a number series may contain a slash (F/26-001), a file name may not.
        var fileName = $"{invoice.No.Replace('/', '-')}.pdf";
        return TypedResults.File(await pdf.CreateAsync(invoice, logo, bankAccount), "application/pdf", fileName);
    }

    private static Task<PostedInvoice?> FindAsync(InvoicingDbContext db, Guid id, CancellationToken cancellationToken) =>
        db.Invoices.AsNoTracking()
            .Include(i => i.Lines).ThenInclude(line => line.Shipments)
            .Include(i => i.VatAmounts)
            .AsSplitQuery()
            .SingleOrDefaultAsync(i => i.Id == id, cancellationToken);

    private static async Task<Results<Created<InvoiceResponse>, NotFound, ValidationProblem, ProblemHttpResult>> PostAsync(
        Guid id,
        PostInvoiceRequest request,
        InvoicingDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        ISalesOrderInvoicing orders,
        IOwnCompany ownCompany,
        IGaplessNumberSeries numberSeries,
        IOutbox outbox,
        TimeProvider clock,
        ClaimsPrincipal user,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        var order = await orders.FindAsync(id, cancellationToken);
        if (order is null)
        {
            return TypedResults.NotFound();
        }

        if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var problem))
        {
            return problem!;
        }

        if (order.Version != expectedVersion)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        var today = BusinessCalendar.Today(clock);
        var errors = InvoiceValidation.Validate(request, order, today);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var quantities = request.Lines!.ToDictionary(line => line!.SalesOrderLineId!.Value, line => line!.Quantity!.Value);

        // Checked on the first read only: any change of the order's lines also changes its version, which Sales
        // compares again in the transaction. The status needs no check: only what was shipped can be invoiced.
        var exceeding = order.Lines
            .Where(line => quantities.TryGetValue(line.Id, out var quantity) && quantity > line.QuantityToInvoice)
            .ToList();
        if (exceeding.Count > 0)
        {
            return ExceedsShipped(exceeding, quantities);
        }

        // The order's copy is as old as the order (BR-08), so completing the customer does not help here.
        if (order.CustomerRegistrationNo.Length == 0 || !SerbianAddress.IsComplete(order.CustomerPostalCode, order.CustomerCity))
        {
            return Incomplete("customer", "The order was created before the customer's registration number, postal code and city were copied to it.");
        }

        var invoiced = order.Lines.Where(line => quantities.ContainsKey(line.Id)).ToList();
        var withoutReason = invoiced.Where(line => line.VatPercent == 0 && line.VatExemption is null).ToList();
        if (withoutReason.Count > 0)
        {
            return VatExemptionReasonMissing(withoutReason);
        }

        var withoutCategory = invoiced.Where(line => line.VatExemption is { Category: null }).ToList();
        if (withoutCategory.Count > 0)
        {
            return VatCategoryMissing(withoutCategory);
        }

        // An e-invoice has one place for the reason of a category. A reason is known by its code, also when its text was corrected.
        var competing = invoiced
            .Where(line => line.VatExemption is not null)
            .GroupBy(line => line.VatExemption!.Category)
            .Where(category => category.Select(line => line.VatExemption!.Code).Distinct().Count() > 1)
            .SelectMany(category => category)
            .ToList();
        if (competing.Count > 0)
        {
            return SeveralVatExemptionReasons(competing);
        }

        var withoutUnit = invoiced.Where(line => line.UnitOfMeasure is null).ToList();
        if (withoutUnit.Count > 0)
        {
            return UnitOfMeasureMissing(withoutUnit);
        }

        var postingDate = request.PostingDate ?? today;
        var postedAt = clock.GetUtcNow();
        var postedBy = user.Identity?.Name ?? string.Empty;

        Created<InvoiceResponse> created = null!;
        ProblemHttpResult? refusal = null;

        // Runs again when another transaction changed the same rows (ADR-0008).
        var outcome = await transaction.RunAsync(async () =>
        {
            refusal = null;
            await transaction.JoinAsync(db, cancellationToken);

            var seller = await ownCompany.FindAsync(cancellationToken);
            if (seller is null)
            {
                refusal = CompanyInformationMissing();
                return false;
            }

            if (!SerbianAddress.IsComplete(seller.PostalCode, seller.City))
            {
                refusal = Incomplete("company_information", "The company has no postal code or city. An Admin enters them with PUT /api/platform/company.");
                return false;
            }

            if (!await orders.TryInvoiceAsync(order, quantities, cancellationToken))
            {
                return false;
            }

            // Sales has locked the order, so no other invoice of it can be posted until this one ends.
            var alreadyCharged = await db.Invoices
                .Where(invoice => invoice.SalesOrderId == id)
                .SelectMany(invoice => invoice.Lines)
                .SelectMany(line => line.Shipments, (line, shipment) => new { line.SalesOrderLineId, shipment.ShipmentId, shipment.Quantity })
                .GroupBy(row => new { row.SalesOrderLineId, row.ShipmentId })
                .Select(rows => new { rows.Key, Quantity = rows.Sum(row => row.Quantity) })
                .ToDictionaryAsync(rows => (rows.Key.SalesOrderLineId, rows.Key.ShipmentId), rows => rows.Quantity, cancellationToken);

            // What credit memos took off those invoices can be charged again (BR-31), but not before SEF has the correction:
            // the old invoice would still count there (BR-34).
            var corrections = await db.EInvoiceSubmissions.AsNoTracking()
                .Where(s => s.CreditMemoId != null && db.CreditMemos.Any(memo => memo.Id == s.CreditMemoId && memo.SalesOrderId == id))
                .ToListAsync(cancellationToken);
            var open = corrections.Where(correction => correction.IsCorrectionOpen).Select(correction => correction.Id).ToList();
            var credited = await db.CreditMemos
                .Where(memo => memo.SalesOrderId == id && !open.Contains(memo.Id))
                .SelectMany(memo => memo.Lines)
                .SelectMany(line => line.Shipments, (line, shipment) => new { line.SalesOrderLineId, shipment.ShipmentId, shipment.Quantity })
                .ToListAsync(cancellationToken);
            foreach (var shipment in credited)
            {
                alreadyCharged[(shipment.SalesOrderLineId, shipment.ShipmentId)] -= shipment.Quantity;
            }

            var waiting = invoiced
                .Select(line => (Line: line, Free: ShipmentAllocation.Free(line, alreadyCharged)))
                .Where(line => quantities[line.Line.Id] > line.Free)
                .ToList();
            if (waiting.Count > 0)
            {
                refusal = CorrectionNotConfirmed(waiting);
                return false;
            }

            var charged = order.Lines
                .Where(line => quantities.ContainsKey(line.Id))
                .ToDictionary(line => line.Id, line => ShipmentAllocation.Allocate(line, quantities[line.Id], alreadyCharged));
            var earliestPostingDate = BusinessCalendar.DateOf(charged.Values.SelectMany(shipments => shipments).Max(shipment => shipment.ShippedAt));
            if (postingDate < earliestPostingDate)
            {
                refusal = DatedBeforeShipment(earliestPostingDate);
                return false;
            }

            var bankAccount = await ownCompany.FindMainBankAccountAsync(cancellationToken);
            var canSend = await db.EInvoicingKeys.AnyAsync(cancellationToken);

            // As late as possible: from here on every other posting of the tenant waits (ADR-0009).
            var no = await numberSeries.NextAsync(NumberSeriesCodes.Invoice, postingDate, cancellationToken);
            var invoice = new PostedInvoice(no, postingDate, seller, order, charged, postedAt, postedBy);
            db.Invoices.Add(invoice);

            // Without an API key the invoice is posted all the same and its submission waits (BR-27).
            var submission = new EInvoiceSubmission(invoice, bankAccount?.AccountNo);
            if (canSend)
            {
                submission.Start(postedBy, bankAccount?.AccountNo, postedAt);
            }

            db.EInvoiceSubmissions.Add(submission);
            await db.SaveChangesAsync(cancellationToken);
            if (canSend)
            {
                await outbox.AddAsync(SubmitEInvoice.MessageType, new SubmitEInvoice(submission.Id, submission.RequestId), cancellationToken);
            }


            created = TypedResults.Created($"/api/invoicing/invoices/{invoice.Id}", InvoiceResponse.From(invoice));
            await idempotentResponse.StoreAsync(created, cancellationToken);
            return true;
        }, cancellationToken);

        if (outcome == CrossModuleOutcome.Conflict)
        {
            return ConcurrencyHeaders.ConcurrentUpdate();
        }

        if (outcome == CrossModuleOutcome.Refused)
        {
            // Otherwise someone changed the order after our first read.
            return refusal ?? ConcurrencyHeaders.PreconditionFailed();
        }

        return created;
    }

    /// <summary>The whole invoice is refused, with what can be invoiced of the lines now.</summary>
    private static ProblemHttpResult CorrectionNotConfirmed(IReadOnlyList<(OrderLineToInvoice Line, decimal Free)> lines) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "SEF has not confirmed that the earlier invoice is corrected.",
            detail: "A part of the quantity was credited, and the correction is not at SEF yet, was rejected or was cancelled there. See GET /api/invoicing/e-invoices (BR-34). Nothing was invoiced.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "invoicing.correction_not_confirmed",
                ["lines"] = lines.Select(line => new { salesOrderLineId = line.Line.Id, itemId = line.Line.ItemId, quantity = line.Free }).ToList(),
            });

    private static ProblemHttpResult CompanyInformationMissing() =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "The company information is missing.",
            detail: "An invoice names the company that issues it. An Admin enters it with PUT /api/platform/company. Nothing was invoiced.",
            extensions: new Dictionary<string, object?> { ["code"] = "invoicing.company_information_missing" });

    /// <summary>A posted invoice cannot be completed later, so it is not posted without what it must say (BR-22).</summary>
    private static ProblemHttpResult Incomplete(string party, string detail) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "The seller or the customer is incomplete.",
            detail: $"{detail} Nothing was invoiced (BR-22).",
            extensions: new Dictionary<string, object?> { ["code"] = $"invoicing.{party}_incomplete" });

    /// <summary>Only a line added before items had a reason can lack it, and only while its item has none either (BR-23).</summary>
    private static ProblemHttpResult VatExemptionReasonMissing(IReadOnlyList<OrderLineToInvoice> lines) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "The reason for a VAT exemption is missing.",
            detail: "An invoice has to say why a line has no VAT, and it cannot be completed later. Give the items of these lines a VAT exemption reason. Nothing was invoiced (BR-23).",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "invoicing.vat_exemption_reason_missing",
                ["lines"] = lines.Select(line => new { salesOrderLineId = line.Id, itemId = line.ItemId }).ToList(),
            });

    /// <summary>Only a line added before reasons had a category can lack it (BR-23).</summary>
    private static ProblemHttpResult VatCategoryMissing(IReadOnlyList<OrderLineToInvoice> lines) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "The VAT category is missing.",
            detail: "These lines have a VAT exemption reason without its official VAT category. Finance enters the category of the reason, "
                + "and the item of the line must still have that reason. Nothing was invoiced (BR-23).",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "invoicing.vat_category_missing",
                ["lines"] = lines.Select(line => new { salesOrderLineId = line.Id, itemId = line.ItemId, vatExemptionCode = line.VatExemption!.Code }).ToList(),
            });

    /// <summary>Two reasons share a VAT category (BR-26). The whole invoice is refused; which lines go together is for finance to say.</summary>
    private static ProblemHttpResult SeveralVatExemptionReasons(IReadOnlyList<OrderLineToInvoice> lines) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Several VAT exemption reasons of one category.",
            detail: "An invoice has at most one VAT exemption reason for every VAT category. Post one invoice for each reason. Nothing was invoiced (BR-26).",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "invoicing.several_vat_exemption_reasons",
                ["lines"] = lines
                    .Select(line => new { salesOrderLineId = line.Id, itemId = line.ItemId, category = line.VatExemption!.Category, vatExemptionCode = line.VatExemption.Code })
                    .ToList(),
            });

    /// <summary>Only a line added before items had a unit can lack it, and only while its item has none either (BR-25).</summary>
    private static ProblemHttpResult UnitOfMeasureMissing(IReadOnlyList<OrderLineToInvoice> lines) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "The unit of measure is missing.",
            detail: "An invoice has to say what a quantity is in. Give the items of these lines a unit of measure. Nothing was invoiced (BR-25).",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "invoicing.unit_of_measure_missing",
                ["lines"] = lines.Select(line => new { salesOrderLineId = line.Id, itemId = line.ItemId }).ToList(),
            });

    /// <summary>The invoice would be older than goods it charges (BR-19).</summary>
    private static ProblemHttpResult DatedBeforeShipment(DateOnly earliestPostingDate) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "The posting date is before a shipment.",
            detail: "An invoice cannot be dated before the shipments it charges (BR-19). Nothing was invoiced.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "invoicing.posting_date_before_shipment",
                ["earliestPostingDate"] = earliestPostingDate,
            });

    /// <summary>A line invoices more than was shipped and is not invoiced yet (BR-05). The whole invoice is refused.</summary>
    private static ProblemHttpResult ExceedsShipped(IReadOnlyList<OrderLineToInvoice> lines, Dictionary<Guid, decimal> quantities) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "More than is left to invoice.",
            detail: "A line invoices at most what was shipped and is not invoiced yet (BR-05). Nothing was invoiced.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "invoicing.quantity_exceeds_shipped",
                ["lines"] = lines
                    .Select(line => new { salesOrderLineId = line.Id, itemId = line.ItemId, toInvoice = line.QuantityToInvoice, requested = quantities[line.Id] })
                    .ToList(),
            });
}
