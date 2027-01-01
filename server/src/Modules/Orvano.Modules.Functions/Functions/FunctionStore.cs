using System.Text.RegularExpressions;
using Npgsql;
using Orvano.Modules.Functions.Builds;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Functions;

/// <summary>The function name rule (spec 0055, AC-5): 1 to 63 lowercase letters, digits and hyphens, a letter or digit at each end.</summary>
internal static partial class FunctionName
{
    // The exported text ends in $, the check in \z: in .NET $ also matches before a last line feed.
    private const string Text = "^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?";

    public const string Pattern = Text + "$";

    public static bool IsValid(string? name) => name is not null && Rule().IsMatch(name);

    [GeneratedRegex(Text + "\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Rule();
}

/// <summary>A function's run limits (spec 0060, AC-1).</summary>
internal sealed record RunLimits(int TimeoutMs, int MemoryMb, int Concurrency);

/// <summary>A <c>functions.functions</c> row with its newest build and its active deployment.</summary>
internal sealed record FunctionRow(FunctionId Id, ProjectId ProjectId, string Name, string Runtime, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    LatestFunctionBuild? LatestBuild, RunLimits Limits, ActiveFunctionDeployment? ActiveDeployment, IReadOnlyList<string> Invoke)
{
    public FunctionInfo ToWire() =>
        new(Id, Name, Runtime, CreatedAt, UpdatedAt, LatestBuild, Limits.TimeoutMs, Limits.MemoryMb, Limits.Concurrency, ActiveDeployment, Invoke);

    public IReadOnlyList<(string Name, object? Value)> Fields() =>
    [
        ("name", Name), ("runtime", Runtime), ("timeout_ms", (long)Limits.TimeoutMs), ("memory_mb", (long)Limits.MemoryMb), ("concurrency", (long)Limits.Concurrency),
        ("invoke", Invoke),
    ];

    public FunctionChanged Changed() => new(Id, Name, Runtime, Limits.TimeoutMs, Limits.MemoryMb, Limits.Concurrency, Invoke);
}

/// <summary>Reads <c>functions.functions</c> with raw SQL in the caller's transaction.</summary>
internal static class FunctionStore
{
    public const string NameIndex = FunctionsDbContext.NameIndex;

    private const string Select = """
        SELECT f.id, f.project_id, f.name, f.runtime, f.created_at, f.updated_at, lb.id, lb.status, lb.created_at,
               f.timeout_ms, f.memory_mb, f.concurrency, ad.id, ad.build_id, ad.activated_at, f.invoke_rules
          FROM functions.functions f
          LEFT JOIN LATERAL (
                SELECT b.id, b.status, b.created_at FROM functions.builds b
                 WHERE b.function_id = f.id ORDER BY b.created_at DESC, b.id DESC LIMIT 1) lb ON true
          LEFT JOIN LATERAL (
                SELECT d.id, d.build_id, d.activated_at FROM functions.deployments d WHERE d.function_id = f.id AND d.active) ad ON true
        """;

    /// <summary>The function by name in the project, or null; a malformed name simply misses. <paramref name="lockClause"/> locks only the function row.</summary>
    public static async Task<FunctionRow?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string name,
        CancellationToken cancellationToken, string lockClause = "")
    {
        if (!FunctionName.IsValid(name))
        {
            return null;
        }

        var locking = lockClause.Length == 0 ? "" : $"{lockClause} OF f";
        await using var command = FunctionsSql.Command($"{Select} WHERE f.project_id = $1 AND f.name = $2 {locking}", connection, transaction,
            FunctionsSql.Uuid(projectId.Value), FunctionsSql.Text(name));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>The function by ID in the project, locking only its row for update (spec 0067), or null.</summary>
    public static async Task<FunctionRow?> FindByIdAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, FunctionId id,
        CancellationToken cancellationToken, string lockClause = "FOR UPDATE")
    {
        var locking = lockClause.Length == 0 ? "" : $"{lockClause} OF f";
        await using var command = FunctionsSql.Command($"{Select} WHERE f.project_id = $1 AND f.id = $2 {locking}", connection, transaction,
            FunctionsSql.Uuid(projectId.Value), FunctionsSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>One page of the project's functions by name then ID, after the given name.</summary>
    public static async Task<List<FunctionRow>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string? afterName,
        Guid? afterId, int limit, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command($"""
            {Select}
             WHERE f.project_id = $1 AND ($2::text IS NULL OR (f.name COLLATE "C", f.id) > ($2::text COLLATE "C", $3::uuid))
             ORDER BY f.name COLLATE "C", f.id LIMIT $4
            """, connection, transaction, FunctionsSql.Uuid(projectId.Value), FunctionsSql.Text(afterName),
            new NpgsqlParameter { Value = afterId is { } id ? id : DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid }, FunctionsSql.Int(limit));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<FunctionRow>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    private static FunctionRow Read(NpgsqlDataReader r) => new(
        FunctionId.From(r.GetGuid(0)), ProjectId.From(r.GetGuid(1)), r.GetString(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4), r.GetFieldValue<DateTimeOffset>(5),
        r.IsDBNull(6) ? null : new LatestFunctionBuild(BuildId.From(r.GetGuid(6)), BuildStatus.Parse(r.GetString(7)), r.GetFieldValue<DateTimeOffset>(8)),
        new RunLimits(r.GetInt32(9), r.GetInt32(10), r.GetInt32(11)),
        r.IsDBNull(12) ? null : new ActiveFunctionDeployment(DeploymentId.From(r.GetGuid(12)), BuildId.From(r.GetGuid(13)), FunctionsSql.TimeOrNull(r, 14)),
        r.GetFieldValue<string[]>(15));
}
