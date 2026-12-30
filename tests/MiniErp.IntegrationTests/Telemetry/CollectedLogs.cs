using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace MiniErp.IntegrationTests.Telemetry;

/// <summary>
/// Keeps every log entry of a host with the scopes it was written in. Like the exporter of OpenTelemetry, which sends
/// entries in batches, it keeps the scopes as objects and reads their values later, when the request is over.
/// </summary>
internal sealed class CollectedLogs : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public ConcurrentQueue<Entry> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    internal sealed record Entry(string Category, LogLevel Level, string Message, IReadOnlyList<object?> Scopes)
    {
        public IReadOnlyDictionary<string, object?> Scope => Scopes
            .OfType<IEnumerable<KeyValuePair<string, object?>>>()
            .SelectMany(values => values)
            .GroupBy(value => value.Key)
            .ToDictionary(values => values.Key, values => values.Last().Value);
    }

    private sealed class Logger(CollectedLogs owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var scopes = new List<object?>();
            owner._scopes.ForEachScope((scope, all) => all.Add(scope), scopes);
            owner.Entries.Enqueue(new Entry(category, logLevel, formatter(state, exception), scopes));
        }
    }
}
