using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Invoicing.CreditMemos.Pdf;
using MiniErp.Invoicing.EInvoicing;
using MiniErp.Invoicing.Invoices;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Numbering;
using MiniErp.Platform.Outbox;
using MiniErp.Platform.Security;
using MiniErp.Platform.Time;
using MiniErp.Sales.Contracts;

namespace MiniErp.Invoicing.CreditMemos;

/// <summary>
/// <c>POST /api/invoicing/invoices/{id}/credit-memos</c> corrects a posted invoice with a new document (BR-06, ADR-0025),
/// and <c>GET /api/invoicing/credit-memos/{id}</c> reads one, also as a PDF (<c>/pdf</c>). Posting gives quantities back to
/// the order, takes a number without gaps and writes the credit memo, in one transaction across Sales, Platform and
/// Invoicing (ADR-0013). No goods move.
/// </summary>
internal static class CreditMemoEndpoints
{
    public static RouteGroupBuilder MapCreditMemoEndpoints(this RouteGroupBuilder invoicing)
    {
        invoicing.MapPost("/invoices/{id:guid}/credit-memos", PostAsync)
            .RequireAuthorization(Permissions.InvoicesWrite)
            .WithName("PostCreditMemo")
            .WithSummary("Credits quantities of an invoice, or a part of their price. Requires If-Match with the ETag of the invoice's order.")
            .AcceptsIdempotencyKey();

        invoicing.MapGet("/credit-memos/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.InvoicesRead)
            .WithName("GetCreditMemo")
            .WithSummary("One posted credit memo with its lines and the VAT per rate.");

        invoicing.MapGet("/credit-memos/{id:guid}/pdf", GetPdfAsync)
            .RequireAuthorization(Permissions.InvoicesRead)
            .Produces(StatusCodes.Status200OK, contentType: "application/pdf")
            .WithName("GetCreditMemoPdf")
            .WithSummary("The printed credit memo as a PDF, made from the posted credit memo on every request.");

        return invoicing;
    }

    private static async Task<Results<Ok<CreditMemoResponse>, NotFound>> GetAsync(Guid id, InvoicingDbContext db, CancellationToken cancellationToken)
    {
        var memo = await FindAsync(db, id, cancellationToken);
        return memo is null ? TypedResults.NotFound() : TypedResults.Ok(CreditMemoResponse.From(memo));
    }

    private static async Task<Results<FileContentHttpResult, NotFound>> GetPdfAsync(
        Guid id, InvoicingDbContext db, IOwnCompany ownCompany, CreditMemoPdf pdf, CancellationToken cancellationToken)
    {
        var memo = await FindAsync(db, id, cancellationToken);
        if (memo is null)
        {
            return TypedResults.NotFound();
        }

        // The prefix of a number series may contain a slash, a file name may not.
        var fileName = $"{memo.No.Replace('/', '-')}.pdf";
        return TypedResults.File(await pdf.CreateAsync(memo, await ownCompany.FindLogoAsync(cancellationToken)), "application/pdf", fileName);
    }

    private static Task<PostedCreditMemo?> FindAsync(InvoicingDbContext db, Guid id, CancellationToken cancellationToken) =>
        db.CreditMemos.AsNoTracking()
            .Include(m => m.Lines).ThenInclude(line => line.Shipments)
            .Include(m => m.VatAmounts)
            .AsSplitQuery()
            .SingleOrDefaultAsync(m => m.Id == id, cancellationToken);

    private static async Task<Results<Created<CreditMemoResponse>, NotFound, ValidationProblem, ProblemHttpResult>> PostAsync(
        Guid id,
        PostCreditMemoRequest request,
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
        // Read outside the transaction: a posted invoice never changes (BR-06).
        var invoice = await db.Invoices.AsNoTracking()
            .Include(i => i.Lines).ThenInclude(line => line.Shipments)
            .SingleOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (invoice is null)
        {
            return TypedResults.NotFound();
        }

        if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var problem))
        {
            return problem!;
        }

        var today = BusinessCalendar.Today(clock);
        var errors = CreditMemoValidation.Validate(request, invoice, today);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var postingDate = request.PostingDate ?? today;
        if (postingDate < invoice.PostingDate)
        {
            return DatedBeforeInvoice(invoice.PostingDate);
        }

        var requested = request.Lines!.ToDictionary(line => line!.InvoiceLineNo!.Value, line => line!);
        var quantities = invoice.Lines
            .Where(line => requested.TryGetValue(line.LineNo, out var asked) && asked.Quantity is not null)
            .ToDictionary(line => line.SalesOrderLineId, line => requested[line.LineNo].Quantity!.Value);
        var postedAt = clock.GetUtcNow();
        var postedBy = user.Identity?.Name ?? string.Empty;

        Created<CreditMemoResponse> created = null!;
        ProblemHttpResult? refusal = null;

        // Runs again when another transaction changed the same rows (ADR-0008).
        var outcome = await transaction.RunAsync(async () =>
        {
            refusal = null;
            await transaction.JoinAsync(db, cancellationToken);

            // First of all: from here on no other invoice or credit memo of the order can be posted, so what is read
            // below stays true.
            if (!await orders.TryLockForCreditAsync(invoice.SalesOrderId, expectedVersion, cancellationToken))
            {
                return false;
            }

            var earlier = await FindEarlierLinesAsync(db, id, cancellationToken);
            var lines = invoice.Lines.Select(line => CreditableLine.From(line, earlier)).ToList();
            var exceeding = lines.Where(line => requested.TryGetValue(line.InvoiceLine.LineNo, out var asked) && Exceeds(line, asked)).ToList();
            if (exceeding.Count > 0)
            {
                refusal = ExceedsInvoice(exceeding);
                return false;
            }

            var corrections = await db.EInvoiceSubmissions.AsNoTracking().Where(s => s.InvoiceId == id && s.CreditMemoId != null).ToListAsync(cancellationToken);
            if (corrections.FirstOrDefault(correction => correction.IsInDispute) is { } rejected)
            {
                refusal = EarlierRejected(rejected.DocumentNo);
                return false;
            }

            // An invoice from before e-invoicing has no submission, and nothing to settle with SEF.
            var submission = await db.EInvoiceSubmissions.OfInvoice(id).SingleOrDefaultAsync(cancellationToken);
            if (submission is { IsUnsettled: true })
            {
                refusal = NotSettled(submission.Status);
                return false;
            }

            var isWhole = earlier.Count == 0 && invoice.Lines.All(line => requested.TryGetValue(line.LineNo, out var asked) && asked.Quantity == line.Quantity);
            if (!isWhole && submission is { Status: not EInvoiceStatus.Accepted })
            {
                refusal = OnlyWhole(submission.Status);
                return false;
            }

            var seller = await ownCompany.FindAsync(cancellationToken);
            if (seller is null || !SerbianAddress.IsComplete(seller.PostalCode, seller.City))
            {
                refusal = SellerIncomplete();
                return false;
            }

            if (quantities.Count > 0)
            {
                await orders.CreditAsync(invoice.SalesOrderId, quantities, cancellationToken);
            }

            var isAtSef = submission is { IsNotAtSef: false };
            if (submission is { IsNotAtSef: true })
            {
                submission.Withdraw(postedAt);
                await db.SaveChangesAsync(cancellationToken);
            }

            var bankAccount = await ownCompany.FindMainBankAccountAsync(cancellationToken);
            var canSend = await db.EInvoicingKeys.AnyAsync(cancellationToken);

            // As late as possible: from here on every other credit memo of the tenant waits (ADR-0009).
            var no = await numberSeries.NextAsync(NumberSeriesCodes.CreditMemo, postingDate, cancellationToken);
            var credits = lines
                .Where(line => requested.ContainsKey(line.InvoiceLine.LineNo))
                .Select(line => requested[line.InvoiceLine.LineNo] switch
                {
                    { Quantity: { } quantity } => new Credit(line, CreditKind.Quantity, quantity, line.UnitPrice),
                    var asked => new Credit(line, CreditKind.Price, line.Quantity, asked.PriceReduction!.Value),
                });
            var memo = new PostedCreditMemo(no, postingDate, request.Reason!.Trim(), seller, invoice, credits, postedAt, postedBy);
            db.CreditMemos.Add(memo);

            // What SEF does not have needs no correction there. Without an API key the submission waits, as for an invoice (BR-33).
            var correction = isAtSef ? new EInvoiceSubmission(memo, cancelsInvoice: isWhole, bankAccount?.AccountNo) : null;
            if (correction is not null)
            {
                if (canSend)
                {
                    correction.Start(postedBy, bankAccount?.AccountNo, postedAt);
                }

                db.EInvoiceSubmissions.Add(correction);
            }

            await db.SaveChangesAsync(cancellationToken);
            if (correction is not null && canSend)
            {
                await outbox.AddAsync(SubmitEInvoice.MessageType, new SubmitEInvoice(correction.Id, correction.RequestId), cancellationToken);
            }

            created = TypedResults.Created($"/api/invoicing/credit-memos/{memo.Id}", CreditMemoResponse.From(memo));
            await idempotentResponse.StoreAsync(created, cancellationToken);
            return true;
        }, cancellationToken);

        return outcome switch
        {
            CrossModuleOutcome.Committed => created,
            // Without a refusal the order was not at the version that the user has seen.
            CrossModuleOutcome.Refused => refusal ?? ConcurrencyHeaders.PreconditionFailed(),
            _ => ConcurrencyHeaders.ConcurrentUpdate(),
        };
    }

    private static Task<List<PostedCreditMemoLine>> FindEarlierLinesAsync(InvoicingDbContext db, Guid invoiceId, CancellationToken cancellationToken) =>
        db.CreditMemos.AsNoTracking()
            .Where(memo => memo.InvoiceId == invoiceId)
            .SelectMany(memo => memo.Lines)
            .Include(line => line.Shipments)
            .ToListAsync(cancellationToken);

    /// <summary>A reduction leaves something of the price; to credit all of it, the quantity is credited.</summary>
    private static bool Exceeds(CreditableLine line, PostCreditMemoLineRequest asked) =>
        asked.Quantity is { } quantity ? quantity > line.Quantity : line.Quantity == 0 || asked.PriceReduction >= line.UnitPrice;

    private static ProblemHttpResult DatedBeforeInvoice(DateOnly earliestPostingDate) =>
        Conflict(
            "invoicing.posting_date_before_invoice", "The posting date is before the invoice.",
            "A credit memo cannot be dated before the invoice it corrects (BR-31).", ("earliestPostingDate", earliestPostingDate));

    /// <summary>The whole credit memo is refused, with what is left of the lines that ask for more.</summary>
    private static ProblemHttpResult ExceedsInvoice(IReadOnlyList<CreditableLine> lines) =>
        Conflict(
            "invoicing.credit_exceeds_invoice", "More than is left of the invoice.",
            "A line credits at most the quantity that is still charged, or a part of the price that is still owed for it, never all of the price (BR-31).",
            ("lines", lines.Select(line => new { invoiceLineNo = line.InvoiceLine.LineNo, itemId = line.InvoiceLine.ItemId, quantity = line.Quantity, unitPrice = line.UnitPrice }).ToList()));

    private static ProblemHttpResult NotSettled(EInvoiceStatus status) =>
        Conflict(
            "invoicing.e_invoice_not_settled", "It is not known whether SEF has the invoice.",
            $"Its e-invoice is {status}. It can be credited once SEF has answered (BR-32).");

    private static ProblemHttpResult OnlyWhole(EInvoiceStatus status) =>
        Conflict(
            "invoicing.only_whole_invoice", "Only the whole invoice can be credited.",
            $"Its e-invoice is {status}. A part of an invoice, or of its price, can be credited once the buyer has accepted it (BR-32).");

    private static ProblemHttpResult EarlierRejected(string creditMemoNo) =>
        Conflict(
            "invoicing.credit_memo_rejected", "An earlier credit memo of the invoice was rejected.",
            $"{creditMemoNo} was rejected by the buyer or cancelled at SEF. When the case is settled with the buyer, confirm it with POST /api/invoicing/credit-memos/{{id}}/e-invoice/settle (BR-34).");

    private static ProblemHttpResult SellerIncomplete() =>
        Conflict(
            "invoicing.company_information_incomplete", "The seller is incomplete.",
            "The company has no postal code or city. An Admin enters them with PUT /api/platform/company (BR-22).");

    private static ProblemHttpResult Conflict(string code, string title, string detail, params (string Name, object Value)[] more)
    {
        var extensions = new Dictionary<string, object?> { ["code"] = code };
        foreach (var (name, value) in more)
        {
            extensions[name] = value;
        }

        return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: title, detail: $"{detail} Nothing was credited.", extensions: extensions);
    }
}
