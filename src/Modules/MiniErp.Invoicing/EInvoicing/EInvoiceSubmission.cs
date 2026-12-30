using MiniErp.Invoicing.CreditMemos;
using MiniErp.Invoicing.Invoices;
using MiniErp.Platform.Database;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>What a submission tells SEF.</summary>
internal enum EInvoiceKind
{
    /// <summary>A posted invoice.</summary>
    Invoice,

    /// <summary>A credit memo for the whole invoice: SEF cancels the invoice, and the buyer has nothing to decide (BR-33).</summary>
    Cancellation,

    /// <summary>A credit memo for a part: a document of its own, which the buyer accepts or rejects (BR-33).</summary>
    CreditNote,
}

/// <summary>How far a submission has come (BR-27).</summary>
internal enum EInvoiceStatus
{
    /// <summary>There was no usable API key. Nothing happens until someone starts the submission.</summary>
    WaitingForApiKey,

    /// <summary>It is sent in the background, again after a pause when no answer came.</summary>
    Pending,

    /// <summary>SEF has it and gave it an id. The buyer has not decided yet, as far as we know.</summary>
    Sent,

    /// <summary>The buyer accepted it.</summary>
    Accepted,

    /// <summary>The buyer rejected it. Nothing happens automatically: a person decides what follows.</summary>
    Rejected,

    /// <summary>SEF does not have it: it refused the first request. Nothing happens until someone starts the submission again.</summary>
    Refused,

    /// <summary>
    /// Nobody knows whether SEF has it: no attempt got an answer, or a repeat was refused after a lost answer. Starting it
    /// again is safe, because it asks with the same request id.
    /// </summary>
    Unanswered,

    /// <summary>The whole invoice was credited before SEF had it, so it is never sent (BR-32).</summary>
    Withdrawn,

    /// <summary>
    /// SEF has cancelled the invoice: both the invoice and its cancellation end here (BR-33). For a credit note, that someone
    /// cancelled it at SEF, so it corrects nothing (BR-34).
    /// </summary>
    Cancelled,
}

/// <summary>
/// The submission of one posted invoice or credit memo to SEF (BR-27, BR-33, ADR-0021, ADR-0026). BC: E-Document. It is apart
/// from the document, which never changes (BR-06), and is created in the transaction that posts it.
/// </summary>
internal sealed class EInvoiceSubmission : ITenantOwned
{
    public const int MaxBankAccountNoLength = 20;

    // For EF Core, which materialises rows through this constructor and private setters.
    private EInvoiceSubmission()
    {
        InvoiceNo = string.Empty;
        RequestedBy = string.Empty;
    }

    /// <param name="bankAccountNo">The company's main account at the posting; null when it has none.</param>
    public EInvoiceSubmission(PostedInvoice invoice, string? bankAccountNo)
    {
        Id = invoice.Id;
        Kind = EInvoiceKind.Invoice;
        InvoiceId = invoice.Id;
        InvoiceNo = invoice.No;
        BankAccountNo = bankAccountNo;
        RequestedBy = invoice.PostedBy;
        RequestId = Guid.NewGuid();
        Status = EInvoiceStatus.WaitingForApiKey;
        CreatedAt = UpdatedAt = invoice.PostedAt;
    }

    /// <param name="cancelsInvoice">It credits the whole invoice, so SEF cancels the invoice instead of getting another document.</param>
    /// <param name="bankAccountNo">The company's main account at the posting; null when it has none.</param>
    public EInvoiceSubmission(PostedCreditMemo memo, bool cancelsInvoice, string? bankAccountNo)
    {
        Id = memo.Id;
        Kind = cancelsInvoice ? EInvoiceKind.Cancellation : EInvoiceKind.CreditNote;
        InvoiceId = memo.InvoiceId;
        InvoiceNo = memo.InvoiceNo;
        CreditMemoId = memo.Id;
        CreditMemoNo = memo.No;
        BankAccountNo = bankAccountNo;
        RequestedBy = memo.PostedBy;
        RequestId = Guid.NewGuid();
        Status = EInvoiceStatus.WaitingForApiKey;
        CreatedAt = UpdatedAt = memo.PostedAt;
    }

    /// <summary>The id of the invoice or of the credit memo: a document is submitted once.</summary>
    public Guid Id { get; private set; }

    public EInvoiceKind Kind { get; private set; }

    /// <summary>The invoice, or the one that the credit memo corrects.</summary>
    public Guid InvoiceId { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public string InvoiceNo { get; private set; }

    /// <summary>Null for an invoice.</summary>
    public Guid? CreditMemoId { get; private set; }

    public string? CreditMemoNo { get; private set; }

    /// <summary>The number of the document that is submitted.</summary>
    public string DocumentNo => CreditMemoNo ?? InvoiceNo;

    public EInvoiceStatus Status { get; private set; }

    /// <summary>
    /// SEF recognises a repeated request by it and answers as it did the first time, so it changes only when
    /// SEF does not have the invoice: it refused the first request, or a person looked there.
    /// </summary>
    public Guid RequestId { get; private set; }

    /// <summary>
    /// A request with this <see cref="RequestId"/> has left or was about to, so SEF may have the invoice until it says
    /// otherwise. Saved before the request, because an attempt cut off by a crash records nothing.
    /// </summary>
    public bool RequestMayHaveArrived { get; private set; }

    /// <summary>When the last request left. Two messages can send one invoice at once, so that one has ended does not mean that both have.</summary>
    public DateTimeOffset? LastRequestAt { get; private set; }

    /// <summary>
    /// Since when this invoice waits for SEF to answer anyone at all (BR-29), to be sent or, when it is sent, to be asked
    /// about after a lost answer (BR-30); null when it does not. Its attempts do not
    /// count meanwhile, so nothing fails, and this is where a person sees the outage.
    /// </summary>
    public DateTimeOffset? PausedSince { get; private set; }

    /// <summary>The id SEF gave the document (<c>SalesInvoiceId</c>). A cancellation gets none.</summary>
    public long? SalesInvoiceId { get; private set; }

    /// <summary>What the buyer wrote with the decision.</summary>
    public string? DecisionComment { get; private set; }

    /// <summary>
    /// When a person confirmed that a credit note that did not succeed is settled with the buyer (BR-34); null until then. The
    /// status stays, because it says what happened at SEF.
    /// </summary>
    public DateTimeOffset? SettledAt { get; private set; }

    public string? SettledBy { get; private set; }

    /// <summary>
    /// The account the buyer is asked to pay to; one that was missing is added at a later start. Kept from the posting, because the attempts can be days apart and all have
    /// to send the same invoice. The PDF prints the current account (ADR-0018).
    /// </summary>
    public string? BankAccountNo { get; private set; }

    /// <summary>Who posted the invoice or last started the submission.</summary>
    public string RequestedBy { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>PostgreSQL's row version (xmin): of two attempts that end at the same time only one is saved.</summary>
    public uint Version { get; private set; }

    /// <summary>A person can start it: nothing is being tried, and SEF does not have it as far as we know.</summary>
    public bool CanStart => SettledAt is null && Status is EInvoiceStatus.WaitingForApiKey or EInvoiceStatus.Refused or EInvoiceStatus.Unanswered;

    /// <summary>
    /// SEF, or a person, has not confirmed yet that the invoice is corrected there, so what the credit memo took off it must
    /// not be invoiced again: SEF would have two valid invoices for the same goods (BR-34).
    /// </summary>
    public bool IsCorrectionOpen => SettledAt is null && Kind switch
    {
        EInvoiceKind.Cancellation => Status != EInvoiceStatus.Cancelled,
        EInvoiceKind.CreditNote => Status is not (EInvoiceStatus.Sent or EInvoiceStatus.Accepted),
        _ => false,
    };

    /// <summary>
    /// SEF can still say something new: about a sent document, and about an accepted credit note, which can be cancelled there
    /// (BR-34). The same for a query: <see cref="EInvoiceQueries.CanChangeAtSef"/>.
    /// </summary>
    public bool CanChangeAtSef => Status == EInvoiceStatus.Sent || (Kind == EInvoiceKind.CreditNote && Status == EInvoiceStatus.Accepted);

    /// <summary>The buyer rejected a credit note, or it was cancelled at SEF, so what the invoice is worth is open until a person settles it (BR-34).</summary>
    public bool IsInDispute => SettledAt is null && Kind == EInvoiceKind.CreditNote && Status is (EInvoiceStatus.Rejected or EInvoiceStatus.Cancelled);

    /// <summary>
    /// A person can say that a credit note is settled, also an unanswered one, which SEF can have although it refuses every repeat. Not a cancellation: SEF says itself whether the invoice is cancelled,
    /// also when that was done by hand, so it is started again.
    /// </summary>
    public bool CanSettle => SettledAt is null && Kind == EInvoiceKind.CreditNote
        && Status is EInvoiceStatus.Rejected or EInvoiceStatus.Cancelled or EInvoiceStatus.Refused or EInvoiceStatus.Unanswered;

    /// <summary>
    /// Nobody can say whether SEF has it or will have it in a moment. Also one that waits for the API key, when the key
    /// became unreadable after a request that got no answer.
    /// </summary>
    public bool IsUnsettled =>
        Status is EInvoiceStatus.Pending or EInvoiceStatus.Unanswered || (Status == EInvoiceStatus.WaitingForApiKey && RequestMayHaveArrived);

    /// <summary>SEF does not have it, and gets it only when someone starts the submission.</summary>
    public bool IsNotAtSef => !IsUnsettled && Status is EInvoiceStatus.WaitingForApiKey or EInvoiceStatus.Refused;

    /// <summary>The whole invoice was credited, so there is nothing left to send (BR-32).</summary>
    public void Withdraw(DateTimeOffset now)
    {
        if (!IsNotAtSef)
        {
            throw new InvalidOperationException($"A submission that is {Status} cannot be withdrawn.");
        }

        Change(EInvoiceStatus.Withdrawn, now);
    }

    /// <summary>The message in the outbox makes the attempts.</summary>
    /// <param name="bankAccountNo">The company's main account now, for an invoice posted before it had one.</param>
    public void Start(string requestedBy, string? bankAccountNo, DateTimeOffset now)
    {
        if (!CanStart)
        {
            throw new InvalidOperationException($"A submission that is {Status} cannot be started.");
        }

        if (Status == EInvoiceStatus.Refused)
        {
            BecomeNewRequest();
        }

        // A repeated request has to say the same as the first one.
        if (!RequestMayHaveArrived)
        {
            BankAccountNo ??= bankAccountNo;
        }

        RequestedBy = requestedBy;
        Change(EInvoiceStatus.Pending, now);
    }

    /// <summary>A request takes at most a minute (<see cref="EInvoicingOptions.HasValidTimeout"/>), so after two none is on its way.</summary>
    public bool MayBeOnItsWay(DateTimeOffset now) => LastRequestAt + TimeSpan.FromMinutes(2) > now;

    /// <summary>
    /// A person has looked at SEF and did not find the invoice, so it can be sent as a new one. If they are wrong, SEF
    /// can get it twice.
    /// </summary>
    public void StartAsNew(string confirmedBy, string? bankAccountNo, DateTimeOffset now)
    {
        if (Status != EInvoiceStatus.Unanswered)
        {
            throw new InvalidOperationException($"A submission that is {Status} is not unanswered.");
        }

        BecomeNewRequest();
        Start(confirmedBy, bankAccountNo, now);
    }

    /// <summary>
    /// To be saved before the request leaves. An unanswered submission, whose failed message was restarted, is pending
    /// again: nobody may call it lost while its request is on the way.
    /// </summary>
    public void RequestLeaves(DateTimeOffset now)
    {
        LastRequestAt = now;
        RequestMayHaveArrived = true;
        Status = EInvoiceStatus.Pending;
    }

    /// <summary>The first request with this <see cref="RequestId"/> got no connection. Not for a later one: the first may have arrived.</summary>
    public void FirstRequestNeverLeft() => RequestMayHaveArrived = false;

    /// <summary>SEF answers nobody at the moment.</summary>
    public void Pause(DateTimeOffset now) => PausedSince ??= now;

    /// <summary>SEF answers again, this invoice or others.</summary>
    public void Resume() => PausedSince = null;

    public void Sent(long salesInvoiceId, DateTimeOffset now)
    {
        SalesInvoiceId = salesInvoiceId;
        Change(EInvoiceStatus.Sent, now);
    }

    /// <summary>The names of SEF for the two decisions of a buyer.</summary>
    private static bool IsDecision(string sefStatus) => sefStatus is "Approved" or "Rejected";

    /// <summary>
    /// Takes over what SEF says about a sent invoice or credit note, when it is a decision. The buyer does not change it any
    /// more (BR-30). That a credit note was cancelled at SEF counts also after it was accepted (BR-34).
    /// </summary>
    public void Decide(string sefStatus, string? comment, DateTimeOffset now)
    {
        if (Kind == EInvoiceKind.CreditNote && CanChangeAtSef && SefClient.IsCancelled(sefStatus))
        {
            Cancelled(now);
            return;
        }

        if (Status != EInvoiceStatus.Sent || !IsDecision(sefStatus))
        {
            return;
        }

        DecisionComment = AnswerText.Clean(comment, EInvoiceAttempt.MaxErrorLength);
        Change(sefStatus == "Approved" ? EInvoiceStatus.Accepted : EInvoiceStatus.Rejected, now);
    }

    /// <summary>SEF says that it is cancelled. For an invoice and for its cancellation, in one save.</summary>
    public void Cancelled(DateTimeOffset now) => Change(EInvoiceStatus.Cancelled, now);

    /// <summary>A person has settled the case with the buyer, outside of this system.</summary>
    public void Settle(string settledBy, DateTimeOffset now)
    {
        if (!CanSettle)
        {
            throw new InvalidOperationException($"A submission of the kind {Kind} that is {Status} cannot be settled.");
        }

        SettledBy = settledBy;
        SettledAt = UpdatedAt = now;
        PausedSince = null;
    }

    public void Refused(DateTimeOffset now) => Change(EInvoiceStatus.Refused, now);

    public void Unanswered(DateTimeOffset now) => Change(EInvoiceStatus.Unanswered, now);

    public void WaitForApiKey(DateTimeOffset now) => Change(EInvoiceStatus.WaitingForApiKey, now);

    private void Change(EInvoiceStatus status, DateTimeOffset now)
    {
        Status = status;
        PausedSince = null;
        UpdatedAt = now;
    }

    private void BecomeNewRequest()
    {
        RequestId = Guid.NewGuid();
        RequestMayHaveArrived = false;
    }
}

internal enum EInvoiceAttemptOutcome
{
    Sent,
    Refused,
    NoAnswer,

    /// <summary>Nothing left the API: the saved key cannot be read.</summary>
    NotSent,

    /// <summary>Not an attempt: a person confirmed that SEF does not have the invoice from the requests before.</summary>
    ConfirmedNotReceived,
}

/// <summary>
/// One attempt to submit an invoice or a credit memo. They are only added, so they tell later which problems are frequent. An attempt that
/// was interrupted (the API stopped) has no row.
/// </summary>
internal sealed class EInvoiceAttempt : ITenantOwned
{
    public const int MaxErrorCodeLength = 100;
    public const int MaxErrorLength = 1000;

    // For EF Core, which materialises rows through this constructor and private setters.
    private EInvoiceAttempt()
    {
        RequestedBy = string.Empty;
    }

    public EInvoiceAttempt(
        EInvoiceSubmission submission, EInvoiceAttemptOutcome outcome, int? httpStatus, string? errorCode, string? error, DateTimeOffset startedAt, DateTimeOffset endedAt)
    {
        Id = Guid.CreateVersion7();
        SubmissionId = submission.Id;
        RequestId = submission.RequestId;
        RequestedBy = submission.RequestedBy;
        Outcome = outcome;
        HttpStatus = httpStatus;
        ErrorCode = AnswerText.Clean(errorCode, MaxErrorCodeLength);
        Error = AnswerText.Clean(error, MaxErrorLength);
        StartedAt = startedAt;
        EndedAt = endedAt;
    }

    /// <summary>For the history, with the request id that is given up. To be made before <see cref="EInvoiceSubmission.StartAsNew"/>.</summary>
    public static EInvoiceAttempt ConfirmedNotReceived(EInvoiceSubmission submission, string confirmedBy, DateTimeOffset now) =>
        new(submission, EInvoiceAttemptOutcome.ConfirmedNotReceived, null, null, null, now, now) { RequestedBy = confirmedBy };

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid SubmissionId { get; private set; }

    public Guid RequestId { get; private set; }

    public string RequestedBy { get; private set; }

    public EInvoiceAttemptOutcome Outcome { get; private set; }

    /// <summary>Null when no answer came at all.</summary>
    public int? HttpStatus { get; private set; }

    /// <summary>The code of SEF, e.g. InvoiceDeliveryDateMissing.</summary>
    public string? ErrorCode { get; private set; }

    public string? Error { get; private set; }

    public DateTimeOffset StartedAt { get; private set; }

    public DateTimeOffset EndedAt { get; private set; }
}

/// <summary>Text from another system, made safe to save.</summary>
internal static class AnswerText
{
    /// <summary>Without control characters, of which PostgreSQL refuses one, and at most as long as its column.</summary>
    public static string? Clean(string? text, int maxLength)
    {
        if (text is null)
        {
            return null;
        }

        var clean = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        if (clean.Length <= maxLength)
        {
            return clean;
        }

        // Never half of a character that takes two places.
        return clean[..(char.IsHighSurrogate(clean[maxLength - 1]) ? maxLength - 1 : maxLength)];
    }
}
