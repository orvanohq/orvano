using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Orvano.Infrastructure.Database;

/// <summary>The states of the migration path rule (spec 0095, AC-7).</summary>
public static class MigrationStates
{
    /// <summary>Every schema has exactly the migrations this image knows.</summary>
    public const string UpToDate = "up_to_date";

    /// <summary>Some migrations this image knows are not applied yet, and none applied is unknown to it.</summary>
    public const string Pending = "pending";

    /// <summary>Some applied migration is unknown to this image and none is pending: a newer Orvano migrated it.</summary>
    public const string NewerDatabase = "newer_database";

    /// <summary>Some applied migration is unknown while others are pending: a baseline was generated again.</summary>
    public const string BaselineChanged = "baseline_changed";
}

/// <summary>One schema's place on the migration path.</summary>
/// <param name="Schema">The platform schema.</param>
/// <param name="Applied">How many migrations its history table holds.</param>
/// <param name="Pending">The IDs this image knows that are not applied, oldest first.</param>
/// <param name="Unknown">The applied IDs this image does not know, oldest first.</param>
public sealed record SchemaMigrationPath(string Schema, int Applied, IReadOnlyList<string> Pending, IReadOnlyList<string> Unknown);

/// <summary>The migration path of a whole database (spec 0095, AC-7).</summary>
/// <param name="State">One of <see cref="MigrationStates"/>.</param>
/// <param name="Schemas">Each platform schema, in registration order.</param>
public sealed record MigrationPathResult(string State, IReadOnlyList<SchemaMigrationPath> Schemas)
{
    /// <summary>How many migrations are pending across every schema.</summary>
    public int PendingCount => Schemas.Sum(s => s.Pending.Count);

    /// <summary>Whether this image may migrate the database (<c>up_to_date</c> or <c>pending</c>).</summary>
    public bool CanMigrate => State is MigrationStates.UpToDate or MigrationStates.Pending;

    /// <summary>The schemas holding a migration this image does not know.</summary>
    public IReadOnlyList<string> UnknownSchemas => [.. Schemas.Where(s => s.Unknown.Count > 0).Select(s => s.Schema)];
}

/// <summary>
/// The migration path rule (spec 0095, AC-7): for each platform schema, the IDs in its history table against the
/// migrations this image carries. A database is migrated only when nothing applied is unknown, so a version never runs
/// EF Core against a database a newer version migrated, or one whose baseline was generated again before the first beta (spec 0102).
/// </summary>
public static class MigrationPath
{
    /// <summary>Classifies each schema's known and applied IDs, given in registration order.</summary>
    public static MigrationPathResult Classify(IEnumerable<(string Schema, IReadOnlyCollection<string> Known, IReadOnlyCollection<string> Applied)> schemas)
    {
        ArgumentNullException.ThrowIfNull(schemas);
        var result = new List<SchemaMigrationPath>();
        foreach (var (schema, known, applied) in schemas)
        {
            var appliedSet = applied.ToHashSet(StringComparer.Ordinal);
            var knownSet = known.ToHashSet(StringComparer.Ordinal);
            result.Add(new SchemaMigrationPath(schema, appliedSet.Count,
                [.. known.Where(id => !appliedSet.Contains(id)).Order(StringComparer.Ordinal)],
                [.. applied.Where(id => !knownSet.Contains(id)).Order(StringComparer.Ordinal)]));
        }

        var unknown = result.Any(s => s.Unknown.Count > 0);
        var pending = result.Any(s => s.Pending.Count > 0);
        var state = (unknown, pending) switch
        {
            (true, true) => MigrationStates.BaselineChanged,
            (true, false) => MigrationStates.NewerDatabase,
            (false, true) => MigrationStates.Pending,
            _ => MigrationStates.UpToDate,
        };
        return new MigrationPathResult(state, result);
    }

    /// <summary>
    /// Classifies a backup manifest, which names only the newest applied migration per schema (spec 0092): a known
    /// newest ID stands for every known ID up to it (EF Core IDs sort by time), an unknown one for itself.
    /// </summary>
    public static MigrationPathResult ClassifyNewest(IEnumerable<(string Schema, IReadOnlyCollection<string> Known)> schemas, IReadOnlyDictionary<string, string> newest)
    {
        ArgumentNullException.ThrowIfNull(schemas);
        ArgumentNullException.ThrowIfNull(newest);
        return Classify(schemas.Select(s =>
        {
            IReadOnlyCollection<string> applied = !newest.TryGetValue(s.Schema, out var id) ? []
                : s.Known.Contains(id) ? [.. s.Known.Where(k => string.CompareOrdinal(k, id) <= 0)]
                : [id];
            return (s.Schema, s.Known, applied);
        }));
    }

    /// <summary>Reads every registered schema's history table on an owner connection and classifies it.</summary>
    internal static async Task<MigrationPathResult> ReadAsync(DatabaseSchemaRegistry registry, IServiceProvider services, NpgsqlConnection ownerConnection, CancellationToken cancellationToken)
    {
        var schemas = new List<(string, IReadOnlyCollection<string>, IReadOnlyCollection<string>)>();
        foreach (var registration in registry.Registrations)
        {
            schemas.Add((registration.Schema, Known(registration, services, ownerConnection), await AppliedAsync(registration.Schema, ownerConnection, cancellationToken).ConfigureAwait(false)));
        }

        return Classify(schemas);
    }

    /// <summary>The migrations a registration's context carries, oldest first.</summary>
    internal static IReadOnlyCollection<string> Known(DatabaseSchemaRegistration registration, IServiceProvider services, NpgsqlConnection ownerConnection)
    {
        using var context = registration.CreateForMigration(services, ownerConnection);
        return [.. context.Database.GetMigrations()];
    }

    /// <summary>Whether a schema has its history table, asked in a way that is no error when it has not.</summary>
    internal static async Task<bool> HasHistoryAsync(string schema, NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var exists = new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection);
        exists.Parameters.Add(new NpgsqlParameter { Value = HistoryTable(schema), NpgsqlDbType = NpgsqlDbType.Text });
        return await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static string HistoryTable(string schema) =>
        $"{ProjectWall.QuoteIdentifier(schema)}.{ProjectWall.QuoteIdentifier(OrvanoDbContextOptions.HistoryTable)}";

    private static async Task<IReadOnlyCollection<string>> AppliedAsync(string schema, NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (!await HasHistoryAsync(schema, connection, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var applied = new List<string>();
        await using var command = new NpgsqlCommand($"SELECT migration_id FROM {HistoryTable(schema)} ORDER BY migration_id", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            applied.Add(reader.GetString(0));
        }

        return applied;
    }
}

/// <summary>The database is not on this image's migration path (spec 0095, AC-7); nothing was changed.</summary>
public sealed class MigrationPathException : Exception
{
    /// <summary>Creates the exception for a refused path.</summary>
    public MigrationPathException(MigrationPathResult path)
        : base(Describe(path))
    {
        Path = path;
    }

    /// <summary>The refused path.</summary>
    public MigrationPathResult? Path { get; }

    /// <summary>Creates the exception.</summary>
    public MigrationPathException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public MigrationPathException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    public MigrationPathException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The operator facing sentence for a refused path.</summary>
    public static string Describe(MigrationPathResult path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var schemas = string.Join(", ", path.UnknownSchemas);
        return path.State == MigrationStates.NewerDatabase
            ? $"This database was migrated by a newer Orvano (the {schemas} schema). Run that version, or roll back with orvano server rollback."
            : $"This database cannot be migrated in place to this version: the {schemas} schema was rebuilt. See https://orvano.dev/docs/operate/upgrades/.";
    }
}
