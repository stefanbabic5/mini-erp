using System.Diagnostics.Metrics;
using MiniErp.Platform;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>What the submission of e-invoices measures. Without the tenant (ADR-0028).</summary>
internal sealed class EInvoicingMetrics(IMeterFactory meters)
{
    private readonly Histogram<double> _submissionDuration = meters.Create($"{Telemetry.Prefix}Invoicing").CreateHistogram(
        "mini_erp.invoicing.submission_duration",
        "s",
        "From the posting of a document until SEF has confirmed it, over all attempts and pauses.",
        tags: null,
        // From one quick attempt to a week without an API key: the default limits are meant for milliseconds.
        new InstrumentAdvice<double> { HistogramBucketBoundaries = [1, 5, 10, 30, 60, 300, 900, 3600, 14400, 86400, 604800] });

    /// <summary>
    /// After the state was saved. The time also contains waiting that is nobody's fault here: for an API key, for a person
    /// after a refusal, for the end of an outage. How long one request takes is in the HTTP metrics of .NET.
    /// </summary>
    public void Submitted(EInvoiceSubmission submission) => _submissionDuration.Record(
        (submission.UpdatedAt - submission.CreatedAt).TotalSeconds,
        new KeyValuePair<string, object?>("document", submission.Kind.ToString()));
}
