using System.Collections.Concurrent;
using System.Diagnostics;
using OpenTelemetry;

namespace MiniErp.IntegrationTests.Telemetry;

/// <summary>
/// Keeps the spans that a host would export. It is added to the host's own OpenTelemetry set-up, so a source that the
/// host does not register is missing here too. Sources are shared by the whole process: a test finds its spans by
/// their trace id or tenant.
/// </summary>
internal sealed class CollectedSpans : BaseProcessor<Activity>
{
    private readonly ConcurrentQueue<Activity> _spans = new();

    public override void OnEnd(Activity data) => _spans.Enqueue(data);

    /// <summary>A span ends a moment after the answer has arrived, so this waits for it.</summary>
    public async Task<Activity> SingleAsync(Func<Activity, bool> condition, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 100 && !_spans.Any(condition); attempt++)
        {
            await Task.Delay(50, cancellationToken);
        }

        return _spans.Single(condition);
    }

    public IReadOnlyList<Activity> Where(Func<Activity, bool> condition) => _spans.Where(condition).ToList();
}
