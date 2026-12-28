namespace MiniErp.Invoicing.EInvoicing;

/// <summary>Where e-invoices go, from the configuration section <c>EInvoicing</c>.</summary>
internal sealed class EInvoicingOptions
{
    public const string Section = "EInvoicing";

    /// <summary>The address of SEF, its demo environment or the simulator (ADR-0020), without the path. There is no default.</summary>
    public Uri? BaseUrl { get; set; }

    /// <summary>How long one request may take. <c>Outbox:HandlerTimeout</c> ends the attempt earlier when it is shorter.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The API key travels in every request, so without encryption only to this computer.</summary>
    public bool HasValidBaseUrl =>
        BaseUrl is { IsAbsoluteUri: true } url && (url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback));

    public bool HasValidTimeout => Timeout > TimeSpan.Zero && Timeout <= TimeSpan.FromMinutes(1);
}
