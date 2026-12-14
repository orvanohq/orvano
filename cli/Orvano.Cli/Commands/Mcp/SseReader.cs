namespace Orvano.Cli.Commands.Mcp;

/// <summary>
/// Reads the <c>data</c> of each event in a <c>text/event-stream</c> body (spec 0072, AC-12): an event's <c>data:</c>
/// lines joined with <c>\n</c>, ended by a blank line or the end of the body. Comments, <c>event</c>, <c>id</c> and
/// <c>retry</c> lines carry nothing the relay writes, and an event with no <c>data</c> is skipped.
/// </summary>
internal static class SseReader
{
    public static IReadOnlyList<string> Events(string body)
    {
        var events = new List<string>();
        List<string>? data = null;
        // \r\n, \n and \r each end a line; a byte order mark before the first line is dropped.
        var text = body.StartsWith('\uFEFF') ? body[1..] : body;
        foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', '\r'))
        {
            if (line.Length == 0)
            {
                Flush();
                continue;
            }

            if (line.StartsWith(':'))
            {
                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            var field = colon < 0 ? line : line[..colon];
            if (field != "data")
            {
                continue;
            }

            var value = colon < 0 ? "" : line[(colon + 1)..];
            if (value.StartsWith(' '))
            {
                value = value[1..];
            }

            (data ??= []).Add(value);
        }

        Flush();
        return events;

        void Flush()
        {
            if (data is not null)
            {
                events.Add(string.Join('\n', data));
                data = null;
            }
        }
    }
}
