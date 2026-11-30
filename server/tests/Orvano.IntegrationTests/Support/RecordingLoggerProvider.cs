using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Orvano.IntegrationTests;

/// <summary>Keeps every log entry in memory so a test can assert on what the host logged.</summary>
public sealed class RecordingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public IReadOnlyCollection<LogEntry> Entries => _entries;

    /// <summary>Every message and exception as one string, for checks that something never appears.</summary>
    public string AllText => string.Join(Environment.NewLine, _entries.Select(e => $"{e.Category} {e.Message} {e.Exception}"));

    public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, _entries, () => _scopes);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    /// <summary>One log entry. <c>Scope</c> holds every key and value from the scopes open when it was written.</summary>
    public sealed record LogEntry(string Category, LogLevel Level, string Message, Exception? Exception = null, IReadOnlyDictionary<string, object?>? Scope = null);

    private sealed class RecordingLogger(string category, ConcurrentQueue<LogEntry> entries, Func<IExternalScopeProvider> scopes) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => scopes().Push(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var scope = new Dictionary<string, object?>();
            scopes().ForEachScope((value, into) =>
            {
                if (value is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var (key, item) in pairs)
                    {
                        into[key] = item;
                    }
                }
                else if (value is IEnumerable<KeyValuePair<string, object>> objects)
                {
                    foreach (var (key, item) in objects)
                    {
                        into[key] = item;
                    }
                }
            }, scope);
            entries.Enqueue(new LogEntry(category, logLevel, formatter(state, exception), exception, scope));
        }
    }
}
