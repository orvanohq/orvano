using System.Text;
using System.Text.RegularExpressions;
using Npgsql;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Functions.Secrets;

/// <summary>The secret name and value rules (spec 0060, AC-7).</summary>
internal static partial class SecretName
{
    // The exported text ends in $, the check in \z: in .NET $ also matches before a last line feed.
    private const string Text = "^[A-Za-z_][A-Za-z0-9_]{0,127}";

    public const string Pattern = Text + "$";

    /// <summary>Whether the name has the shape of an environment variable name.</summary>
    public static bool IsValid(string? name) => name is not null && Rule().IsMatch(name);

    /// <summary>Whether the sandbox sets the name itself or it starts with <c>ORVANO_</c>, in any case: kept for the sandbox and feature 57's context.</summary>
    public static bool IsReserved(string name) =>
        SandboxEnv.IsReserved(name) || name.StartsWith("ORVANO_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The value's UTF-8 byte count when it is 1 to <see cref="SecretOptions.MaxValueBytes"/> bytes of valid Unicode with
    /// no NUL; else null. Never says why in a way that repeats the value.
    /// </summary>
    public static int? ValueBytes(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var bytes = Strict.GetByteCount(value);
            return bytes <= SecretOptions.MaxValueBytes ? bytes : null;
        }
        catch (EncoderFallbackException)
        {
            return null;
        }
    }

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [GeneratedRegex(Text + "\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Rule();
}

/// <summary>A <c>functions.secrets</c> row without its value.</summary>
internal sealed record SecretRow(string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public SecretInfo ToWire() => new(Name, CreatedAt, UpdatedAt);
}

/// <summary>
/// Reads and writes <c>functions.secrets</c> with raw SQL in the caller's transaction (spec 0060). A value is stored
/// only as <see cref="ISecretProtector"/> output under the project's scope, <see cref="Purpose"/> and the name as context.
/// </summary>
internal static class SecretStore
{
    /// <summary>The <see cref="ISecretProtector"/> purpose of a project secret.</summary>
    public const string Purpose = "functions.secret";

    /// <summary>
    /// The bytes <see cref="ISecretProtector"/> adds to a value (version, key ID, nonce, tag): a stored value's plaintext
    /// length is its sealed length less this (pinned by <c>FunctionSecretTests</c>).
    /// </summary>
    public const int SealedOverhead = 45;

    /// <summary>The per project lock every secret set takes before it counts (spec 0060, AC-7).</summary>
    public static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction,
            FunctionsSql.Text($"orvano.secrets:{projectId}"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The project's secret count and the UTF-8 bytes its names and plaintext values take together.</summary>
    public static async Task<(long Count, long Bytes)> TotalsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command(
            $"SELECT count(*), COALESCE(sum(octet_length(name) + octet_length(value) - {SealedOverhead}), 0)::bigint FROM functions.secrets WHERE project_id = $1",
            connection, transaction, FunctionsSql.Uuid(projectId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>The named secret's times and its plaintext length, or null.</summary>
    public static async Task<(SecretRow Row, int ValueBytes)?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string name,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command(
            $"SELECT name, created_at, updated_at, octet_length(value) - {SealedOverhead} FROM functions.secrets WHERE project_id = $1 AND name = $2 FOR UPDATE",
            connection, transaction, FunctionsSql.Uuid(projectId.Value), FunctionsSql.Text(name));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (new SecretRow(reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetFieldValue<DateTimeOffset>(2)), reader.GetInt32(3))
            : null;
    }

    /// <summary>Every secret of the project, sealed, by name: what the invoker opens for one call.</summary>
    public static async Task<List<(string Name, byte[] Sealed)>> ReadAllAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("SELECT name, value FROM functions.secrets WHERE project_id = $1 ORDER BY name COLLATE \"C\"", connection,
            transaction, FunctionsSql.Uuid(projectId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<(string, byte[])>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add((reader.GetString(0), reader.GetFieldValue<byte[]>(1)));
        }

        return rows;
    }

    /// <summary>One page of the project's secrets by name, after the given name.</summary>
    public static async Task<List<SecretRow>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string? after, int limit,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            SELECT name, created_at, updated_at FROM functions.secrets
             WHERE project_id = $1 AND ($2::text IS NULL OR name COLLATE "C" > $2::text COLLATE "C")
             ORDER BY name COLLATE "C" LIMIT $3
            """, connection, transaction, FunctionsSql.Uuid(projectId.Value), FunctionsSql.Text(after), FunctionsSql.Int(limit));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<SecretRow>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new SecretRow(reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetFieldValue<DateTimeOffset>(2)));
        }

        return rows;
    }
}
