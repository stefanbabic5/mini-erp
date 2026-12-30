namespace MiniErp.Invoicing.EInvoicing;

/// <summary>Where e-invoices go, from the configuration section <c>EInvoicing</c>.</summary>
internal sealed class EInvoicingOptions
{
    public const string Section = "EInvoicing";

    /// <summary>The address of SEF, its demo environment or the simulator (ADR-0020), without the path. There is no default.</summary>
    public Uri? BaseUrl { get; set; }

    /// <summary>How long one request may take.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The API key travels in every request, so without encryption only to this computer.</summary>
    public bool HasValidBaseUrl =>
        BaseUrl is { IsAbsoluteUri: true } url && (url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback));

    /// <summary>At most a minute: <see cref="EInvoiceSubmission.MayBeOnItsWay"/> relies on it.</summary>
    public bool HasValidTimeout => Timeout > TimeSpan.Zero && Timeout <= TimeSpan.FromMinutes(1);

    /// <summary>
    /// The outbox must not cut a request off before its time is over, or an outage of SEF would never be noticed (BR-29).
    /// The 5 seconds are for the work before the request. The second request that follows a refused cancellation (BR-33) is not
    /// counted: when both are slow it can be cut off. That counts as a failed attempt, and after the last one the cancellation is
    /// unanswered and can be started again.
    /// </summary>
    public bool FitsInto(TimeSpan handlerTimeout) => Timeout + TimeSpan.FromSeconds(5) <= handlerTimeout;
}
