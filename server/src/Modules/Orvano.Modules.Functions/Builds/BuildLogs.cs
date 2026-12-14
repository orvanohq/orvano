using System.Text;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Builds;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Functions;

namespace Orvano.Modules.Functions.Builds;

/// <summary>One line waiting to be stored.</summary>
internal readonly record struct PendingLine(FunctionBuildLogSource Stream, string Text);

/// <summary>
/// Appends log lines to <c>functions.build_logs</c> under the build row lock the caller holds (spec 0055, AC-8): each
/// line cleaned, <c>seq</c> from the build's <c>log_lines</c>, and the one <c>log truncated</c> line at the cap.
/// </summary>
internal static class BuildLogs
{
    /// <summary>Stores what fits and returns the build with its new counters.</summary>
    public static async Task<BuildRow> AppendAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BuildRow build, IReadOnlyList<PendingLine> lines,
        long maxBytes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (count, bytes, truncated) = (build.LogLines, build.LogBytes, build.LogTruncated);
        var seqs = new List<int>();
        var streams = new List<short>();
        var texts = new List<string>();
        void Store(FunctionBuildLogSource stream, string text, int size)
        {
            count++;
            bytes += size;
            seqs.Add(count);
            streams.Add((short)stream);
            texts.Add(text);
        }

        foreach (var line in lines)
        {
            if (truncated)
            {
                break;
            }

            var text = BuildLogText.Clean(line.Text);
            var size = Encoding.UTF8.GetByteCount(text) + 1;
            if (line.Stream == FunctionBuildLogSource.System && text == BuildLogText.Truncated)
            {
                // The executor's own cap came first: its line is the one truncation line.
                Store(line.Stream, text, size);
                truncated = true;
            }
            else if (bytes + size > maxBytes)
            {
                Store(FunctionBuildLogSource.System, BuildLogText.Truncated, BuildLogText.Truncated.Length + 1);
                truncated = true;
            }
            else
            {
                Store(line.Stream, text, size);
            }
        }

        if (seqs.Count == 0)
        {
            return build;
        }

        await using (var insert = FunctionsSql.Command("""
            INSERT INTO functions.build_logs (build_id, seq, project_id, stream, text, at)
            SELECT $1, u.seq, $2, u.stream, u.text, $3 FROM unnest($4::integer[], $5::smallint[], $6::text[]) AS u(seq, stream, text)
            """, connection, transaction, FunctionsSql.Uuid(build.Id.Value), FunctionsSql.Uuid(build.ProjectId.Value), FunctionsSql.Time(now),
            new NpgsqlParameter { Value = seqs.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer },
            new NpgsqlParameter { Value = streams.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Smallint },
            new NpgsqlParameter { Value = texts.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text }))
        {
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var update = FunctionsSql.Command("UPDATE functions.builds SET log_lines = $2, log_bytes = $3, log_truncated = $4 WHERE id = $1",
            connection, transaction, FunctionsSql.Uuid(build.Id.Value), FunctionsSql.Int(count), FunctionsSql.Long(bytes), FunctionsSql.Bool(truncated)))
        {
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return build with { LogLines = count, LogBytes = bytes, LogTruncated = truncated };
    }
}

/// <summary>The stored source of a build log line (spec 0055, AC-8).</summary>
internal static class BuildLogSources
{
    public static FunctionBuildLogSource Of(string? stream) => stream switch
    {
        "stderr" => FunctionBuildLogSource.Stderr,
        "system" => FunctionBuildLogSource.System,
        _ => FunctionBuildLogSource.Stdout,
    };
}
