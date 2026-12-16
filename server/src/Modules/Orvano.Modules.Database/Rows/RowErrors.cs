using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Database.Rows;

/// <summary>
/// The Rows API's problems, and Postgres refusals mapped to them (spec 0032, AC-16). A mapped problem names no hidden
/// row and no value; the log line holds only the SQLSTATE, the constraint and the table, never the message, detail or
/// a parameter.
/// </summary>
internal static partial class RowErrors
{
    public static ApiException Validation(IReadOnlyList<FieldError> errors) =>
        new(PlatformErrors.ValidationFailed, errors.Count == 1 ? "1 field failed validation." : $"{errors.Count} fields failed validation.", errors: errors);

    public static ApiException TableNotFound(string table) =>
        new(DatabaseErrors.TableNotFound, $"This database has no table named {Shorten(table)}.");

    /// <summary>
    /// <see cref="Map"/> for a statement on <paramref name="database"/>: a schema dropped under the request (<c>3F000</c>,
    /// its database deleted) answers <c>404</c> <c>db.database_not_found</c> (spec 0094, AC-11).
    /// </summary>
    public static ApiException? MapIn(Databases.TargetDatabase database, PostgresException exception, RowSchema schema, RowTable table, bool delete, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(exception);
        return exception.SqlState == PostgresErrorCodes.InvalidSchemaName
            ? Databases.DatabaseDirectory.NotFound(database.Name)
            : Map(exception, schema, table, delete, logger);
    }

    public static ApiException RowNotFound(string table) =>
        new(DatabaseErrors.RowNotFound, $"The table {table} has no row with that ID that you can read.");

    public static ApiException Denied(string table, string action) =>
        new(DatabaseErrors.PermissionDenied, $"The rules of {table} do not let you {action} this row.");

    /// <summary>The problem for a Postgres refusal, or null when it is not one of the mapped codes (a <c>500</c>).</summary>
    public static ApiException? Map(PostgresException exception, RowSchema schema, RowTable table, bool delete, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Refused(logger, exception.SqlState, exception.ConstraintName, exception.TableName);
        var column = exception.ColumnName is { } named && table.Find(named) is not null ? named : null;
        switch (exception.SqlState)
        {
            case PostgresErrorCodes.UniqueViolation:
                var columns = exception.ConstraintName is { } index && table.UniqueIndexes.TryGetValue(index, out var found)
                    ? found
                    : exception.ConstraintName == Changes.SqlText.PrimaryKeyName(table.Name) ? ["id"] : null;
                return new ApiException(DatabaseErrors.UniqueViolation, columns is null
                    ? $"A unique index of {table.Name} already holds this value."
                    : $"A row of {table.Name} already holds this value of {string.Join(", ", columns)}.");

            case PostgresErrorCodes.ForeignKeyViolation when delete:
                return schema.ForeignKey(exception.ConstraintName) is { } reference
                    ? new ApiException(DatabaseErrors.RowReferenced, $"Rows of {reference.Table} still point at this row through {reference.Column}.")
                    : new ApiException(DatabaseErrors.RowReferenced, "Other rows still point at this row.");

            case PostgresErrorCodes.ForeignKeyViolation:
                var field = schema.ForeignKey(exception.ConstraintName) is { } relation && relation.Table == table.Name ? relation.Column : "body";
                return new ApiException(DatabaseErrors.RelationNotFound, "A related row does not exist.",
                    errors: [new FieldError("body", field, "not_found", "No row of the target table has this ID.")]);

            case PostgresErrorCodes.InsufficientPrivilege:
                return new ApiException(DatabaseErrors.PermissionDenied, $"The rules of {table.Name} do not allow this change.");

            case PostgresErrorCodes.QueryCanceled:
                return new ApiException(DatabaseErrors.QueryTimeout, "The statement passed its time limit and was stopped.");

            case PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure:
                return new ApiException(DatabaseErrors.RowLocked, "Another request held the row, so this one stopped and changed nothing.");

            case PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.NotNullViolation or PostgresErrorCodes.CheckViolation:
                return new ApiException(DatabaseErrors.SchemaChanged, $"The table {table.Name} changed during the request, so nothing changed.");

            case PostgresErrorCodes.NumericValueOutOfRange or PostgresErrorCodes.InvalidDatetimeFormat or PostgresErrorCodes.DatetimeFieldOverflow
                or PostgresErrorCodes.CharacterNotInRepertoire or PostgresErrorCodes.InvalidParameterValue or PostgresErrorCodes.InvalidTextRepresentation:
                return Validation([new FieldError("body", column ?? "body", "invalid_value", "Postgres refused this value.")]);

            case PostgresErrorCodes.ProgramLimitExceeded:
                return Validation([new FieldError("body", column ?? "body", "too_long", "The value is too large for Postgres to store or index.")]);

            default:
                return null;
        }
    }

    private static string Shorten(string text) => text.Length <= 63 ? text : text[..63] + "…";

    [LoggerMessage(EventId = 3201, Level = LogLevel.Information, Message = "Postgres refused a rows statement: {SqlState} {Constraint} {Table}")]
    private static partial void Refused(ILogger logger, string sqlState, string? constraint, string? table);
}
