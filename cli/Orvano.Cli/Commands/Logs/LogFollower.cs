using System.Text.Json.Nodes;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Logs;

/// <summary>
/// The loop of <c>logs --follow</c> (spec 0070, AC-21): every <see cref="LogsCommand.PollInterval"/> it reads from
/// <see cref="LogsCommand.Overlap"/> before the newest entry it printed, walks every page, and prints each ID once. It
/// forgets IDs older than the overlap, so its memory stays bounded, and it waits out a busy server. An entry older than
/// <paramref name="floor"/> is never printed: the overlap reaches back past what the command was asked for.
/// </summary>
internal sealed class LogFollower(CliContext context, DateTimeOffset newest, DateTimeOffset? floor = null)
{
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private readonly DateTimeOffset _floor = Cut(floor ?? DateTimeOffset.MinValue);
    private DateTimeOffset _newest = newest;
    private int _busy;

    /// <summary>Where the next poll starts, to the millisecond the query carries: an ID is remembered as far back as the query reads.</summary>
    public DateTimeOffset From => Cut(_newest - LogsCommand.Overlap);

    /// <summary>How many IDs it remembers (bounded by the overlap window).</summary>
    public int Remembered => _seen.Count;

    /// <summary>Prints the entries whose IDs it has not printed, in order, and remembers them.</summary>
    public void Print(IEnumerable<JsonObject> entries)
    {
        foreach (var entry in entries)
        {
            var id = entry["id"]?.GetValue<string>() ?? "";
            if (LogsCommand.At(entry) < _floor || !_seen.TryAdd(id, LogsCommand.At(entry)))
            {
                continue;
            }

            if (LogsCommand.At(entry) > _newest)
            {
                _newest = LogsCommand.At(entry);
            }

            context.Host.Out.WriteLine(context.Json ? entry.ToJsonString(Output.Relaxed) : LogsCommand.Line(entry));
        }

        context.Host.Out.Flush();
        var horizon = From;
        foreach (var old in _seen.Where(s => s.Value < horizon).Select(s => s.Key).ToList())
        {
            _seen.Remove(old);
        }
    }

    /// <summary>
    /// Polls until the command is stopped. <paramref name="read"/> reads one page from a start time; every page of one
    /// poll uses the start the poll began with, so its cursor stays valid.
    /// </summary>
    public async Task RunAsync(Func<DateTimeOffset, string?, Task<LogsCommand.LogAnswer>> read, CancellationToken cancellationToken)
    {
        while (true)
        {
            await context.Host.Delay(LogsCommand.PollInterval, cancellationToken).ConfigureAwait(false);
            string? cursor = null;
            var from = From;
            try
            {
                do
                {
                    var page = await read(from, cursor).ConfigureAwait(false);
                    Print((page.Body["data"] as JsonArray ?? []).OfType<JsonObject>());
                    cursor = page.Body["next_cursor"] is JsonValue next ? next.GetValue<string>() : null;
                }
                while (cursor is not null);

                _busy = 0;
            }
            catch (CliException e) when (Busy(e))
            {
                var wait = e.RetryAfter is { } seconds
                    ? TimeSpan.FromSeconds(Math.Min(seconds, LogsCommand.MaxRetryAfter.TotalSeconds))
                    : TimeSpan.FromSeconds(Math.Min(LogsCommand.MaxBackoff.TotalSeconds, 2 << Math.Min(_busy, 4)));
                _busy++;
                context.Output.Notice($"Logs are busy, trying again in {wait.TotalSeconds:0}s.");
                await context.Host.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
            catch (NotSentException)
            {
                var wait = TimeSpan.FromSeconds(Math.Min(LogsCommand.MaxBackoff.TotalSeconds, 2 << Math.Min(_busy, 4)));
                _busy++;
                context.Output.Notice($"Logs are busy, trying again in {wait.TotalSeconds:0}s.");
                await context.Host.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static DateTimeOffset Cut(DateTimeOffset time) => time.AddTicks(-(time.Ticks % TimeSpan.TicksPerMillisecond));

    private static bool Busy(CliException e) => e.Status == 429 || e.Code is "logs.busy" or "cli.network" or "cli.timeout";
}
