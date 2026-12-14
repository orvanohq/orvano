using System.Text;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Builds;
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Builds;

/// <summary>One build log line waiting to be stored.</summary>
internal readonly record struct PendingSiteLine(FunctionBuildLogSource Stream, string Text);

/// <summary>
/// Appends lines to <c>sites.build_logs</c> under the deployment row lock the caller holds (spec 0082, AC-7, as spec 0055
/// AC-8): each line cleaned, <c>seq</c> from the deployment's <c>log_lines</c>, and the one <c>log truncated</c> line at the cap.
/// </summary>
internal static class SiteBuildLogs
{
    public static async Task<DeploymentRow> AppendAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, DeploymentRow deployment,
        IReadOnlyList<PendingSiteLine> lines, long maxBytes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (count, bytes, truncated) = (deployment.LogLines, deployment.LogBytes, deployment.LogTruncated);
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
            return deployment;
        }

        await using (var insert = SitesSql.Command("""
            INSERT INTO sites.build_logs (deployment_id, seq, project_id, stream, text, at)
            SELECT $1, u.seq, $2, u.stream, u.text, $3 FROM unnest($4::integer[], $5::smallint[], $6::text[]) AS u(seq, stream, text)
            """, connection, transaction, SitesSql.Uuid(deployment.Id.Value), SitesSql.Uuid(deployment.ProjectId.Value), SitesSql.Time(now),
            new NpgsqlParameter { Value = seqs.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer },
            new NpgsqlParameter { Value = streams.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Smallint },
            new NpgsqlParameter { Value = texts.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text }))
        {
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var update = SitesSql.Command("UPDATE sites.deployments SET log_lines = $2, log_bytes = $3, log_truncated = $4 WHERE id = $1",
            connection, transaction, SitesSql.Uuid(deployment.Id.Value), SitesSql.Int(count), SitesSql.Long(bytes), SitesSql.Bool(truncated)))
        {
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return deployment with { LogLines = count, LogBytes = bytes, LogTruncated = truncated };
    }

    /// <summary>The lines after <paramref name="after"/>, at most <paramref name="limit"/>.</summary>
    public static async Task<List<FunctionBuildLogLine>> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        SiteDeploymentId deploymentId, int after, int limit, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command(
            "SELECT seq, stream, text, at FROM sites.build_logs WHERE deployment_id = $1 AND project_id = $2 AND seq > $3 ORDER BY seq LIMIT $4",
            connection, transaction, SitesSql.Uuid(deploymentId.Value), SitesSql.Uuid(projectId.Value), SitesSql.Int(after), SitesSql.Int(limit));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var lines = new List<FunctionBuildLogLine>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            lines.Add(new FunctionBuildLogLine(reader.GetInt32(0), (FunctionBuildLogSource)reader.GetInt16(1), reader.GetString(2),
                reader.GetFieldValue<DateTimeOffset>(3)));
        }

        return lines;
    }

    public static FunctionBuildLogSource SourceOf(string? stream) => stream switch
    {
        "stderr" => FunctionBuildLogSource.Stderr,
        "system" => FunctionBuildLogSource.System,
        _ => FunctionBuildLogSource.Stdout,
    };
}
