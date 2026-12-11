using System.Collections.Concurrent;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace SPCCSHelpers.Tests.TestUtilities;

/// <summary>
/// Minimal Serilog sink that keeps every event in memory so tests can assert on what was logged.
///
/// The helpers capture <c>Log.ForContext&lt;T&gt;()</c> when they are constructed, so install the logger
/// (via <see cref="InstallAsGlobalLogger"/>) BEFORE constructing the object under test.
/// </summary>
public sealed class CollectingSink : ILogEventSink
{
    private readonly ConcurrentQueue<LogEvent> _events = new();

    public IReadOnlyCollection<LogEvent> Events => _events.ToArray();

    public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);

    public IEnumerable<string> RenderedMessages(string? sourceContextContains = null)
    {
        return Events
            .Where(e => sourceContextContains == null ||
                        (e.Properties.TryGetValue("SourceContext", out var ctx) &&
                         ctx.ToString().Contains(sourceContextContains, StringComparison.Ordinal)))
            .Select(e => e.RenderMessage());
    }

    public static CollectingSink InstallAsGlobalLogger()
    {
        var sink = new CollectingSink();
        Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        return sink;
    }
}
