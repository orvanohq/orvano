using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Rows;

/// <summary>
/// What one engine call runs in: an open transaction the caller hands it (spec 0030's caller runner), the caller, the
/// database (spec 0094, AC-12) and the schema version read in that transaction, and the one time of the change.
/// </summary>
internal sealed record RowContext(TenantTransaction Transaction, PermissionCaller Caller, Databases.TargetDatabase Database, OrganizationId? Organization, RowSchema Schema, DateTimeOffset Now)
{
    public ProjectId Project => Database.Project;

    public string SchemaName { get; } = ProjectSchema.Quote(ProjectSchema.SchemaName(Database.Project, Database.Id));

    /// <summary>A guest writes as the actor <c>anonymous</c> (spec 0032, AC-18).</summary>
    public bool Anonymous => Caller.Kind == CallerKind.Guest;

    /// <summary>
    /// The IDs of the rows this transaction created so far (spec 0038, AC-6). A relation value naming one skips the
    /// readability check: the caller made that row, and the foreign key still holds.
    /// </summary>
    public HashSet<Guid> Created { get; } = [];
}

/// <summary>
/// The one row engine (spec 0032): list, count, get, create (one or many), update and delete on a transaction it is
/// handed. It knows no HTTP; each write writes its event and audit row in the transaction, so a server transaction
/// (feature 32) composes several writes and commits once. Postgres refusals come out as <see cref="PostgresException"/>
/// for the caller to map with <see cref="RowErrors.Map"/>.
/// </summary>
internal sealed class RowEngine(IOutboxWriter outbox, IAuditWriter audit, IFileReferences files)
{
    private const string AuditTarget = "row";

    private static readonly string[] SystemInsertColumns = ["\"id\"", "\"owner_id\""];

    public static async Task<(IReadOnlyList<JsonElement> Rows, IReadOnlyList<object?[]> Keys)> ListAsync(RowContext context, RowTable table, IReadOnlyList<Condition> conditions,
        IReadOnlyList<SortKey> sort, Selection selection, IReadOnlyList<object?>? after, int limit, CancellationToken cancellationToken)
    {
        var keys = RowSql.Order(table, sort);
        var shape = new RowReadShape(context.SchemaName, table, selection, keys);
        var parameters = new SqlParameters();
        var where = RowSql.Where(conditions, parameters);
        if (after is not null)
        {
            where += " AND " + RowSql.Keyset(keys, after, parameters);
        }

        var sql = $"{shape.From} WHERE {where} ORDER BY {RowSql.OrderBy(keys)} LIMIT {parameters.Add(new NpgsqlParameter { Value = limit, NpgsqlDbType = NpgsqlDbType.Integer })}";
        var rows = new List<JsonElement>();
        var cursorKeys = new List<object?[]>();
        await using var command = parameters.Command(sql, context.Transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var (row, values) = shape.Read(reader);
            rows.Add(row);
            cursorKeys.Add([.. values.Select((v, i) => RowValues.Key(keys[i].Column, v))]);
        }

        return (rows, cursorKeys);
    }

    /// <summary>The sort keys of a list (sort columns, then <c>id</c>), in the order a cursor carries them.</summary>
    public static IReadOnlyList<SortKey> KeysOf(RowTable table, IReadOnlyList<SortKey> sort) => RowSql.Order(table, sort);

    public static async Task<long> CountAsync(RowContext context, RowTable table, IReadOnlyList<Condition> conditions, CancellationToken cancellationToken)
    {
        var parameters = new SqlParameters();
        var sql = $"SELECT count(*) FROM {context.SchemaName}.{table.Quoted} AS r WHERE {RowSql.Where(conditions, parameters)}";
        await using var command = parameters.Command(sql, context.Transaction);
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public static async Task<JsonElement?> GetAsync(RowContext context, RowTable table, Guid id, Selection selection, CancellationToken cancellationToken)
    {
        var found = await ReadByIdsAsync(context, table, [id], selection, cancellationToken).ConfigureAwait(false);
        return found.TryGetValue(id, out var row) ? row : null;
    }

    /// <summary>
    /// Creates the rows in one statement per chunk and answers each, in input order: the selected fields when the caller
    /// may read the row, else only its ID. <paramref name="bulk"/> names fields <c>rows[i].column</c> in errors.
    /// </summary>
    public async Task<IReadOnlyList<(Guid Id, JsonElement Answer)>> CreateAsync(RowContext context, RowTable table, IReadOnlyList<RowInput> inputs, Selection selection,
        bool bulk, CancellationToken cancellationToken, IReadOnlyList<Guid>? madeIds = null)
    {
        // IDs ascend in input order: sorted as Postgres orders UUIDs (their text). A server transaction makes and sorts
        // its IDs for every step together (spec 0038, AC-6) and hands them in.
        if (madeIds is not null && madeIds.Count != inputs.Count)
        {
            throw new ArgumentException("One made ID per row is required.", nameof(madeIds));
        }

        var ids = madeIds?.ToList() ?? Enumerable.Range(0, inputs.Count).Select(_ => Guid.CreateVersion7()).OrderBy(g => g.ToString("D"), StringComparer.Ordinal).ToList();
        var owners = inputs.Select(input => context.Caller.Bypass ? input.ValueOf(table.Find("owner_id")!) as Guid? : context.Caller.UserId).ToList();

        await CheckRelationsAsync(context, table, inputs, bulk, cancellationToken).ConfigureAwait(false);
        await CheckFilesAsync(context, table, inputs, bulk, cancellationToken).ConfigureAwait(false);
        var (now, canonical) = await CanonicalAsync(context, table, inputs, cancellationToken).ConfigureAwait(false);
        await InsertAsync(context, table, inputs, ids, owners, cancellationToken).ConfigureAwait(false);
        context.Created.UnionWith(ids);

        var built = inputs.Select((input, i) => Build(table, input, ids[i], owners[i], now, canonical)).ToList();
        await WriteEventsAsync(context, table, RowCreated.Definition,
            [.. built.Select((row, i) => (Payload: new RowCreated(table.Name, row.ToJson(), context.Database.Name, context.Database.Id), row.Id, Diff: AuditDiff.Of(null, CreatedDiff(table, row, inputs[i]))))],
            cancellationToken).ConfigureAwait(false);

        var readable = built.Where(row => table.Rules.CanRead(context.Caller, row.Owner)).Select(row => row.Id).ToHashSet();
        var reread = selection.Expansions.Count > 0 && readable.Count > 0
            ? await ReadByIdsAsync(context, table, [.. readable], selection, cancellationToken).ConfigureAwait(false)
            : null;
        return [.. built.Select(row => (row.Id, readable.Contains(row.Id)
            ? reread is null ? row.Project(selection) : reread.TryGetValue(row.Id, out var read) ? read : RowSql.IdOnly(row.Id)
            : RowSql.IdOnly(row.Id)))];
    }

    /// <summary>
    /// Updates one row: locks it with <c>FOR UPDATE</c> (which applies the read and update rules), tells a hidden row
    /// (<c>404</c>) from a forbidden one (<c>403</c>), checks relations, then writes and answers the row after.
    /// </summary>
    /// <remarks>
    /// With a <paramref name="guard"/> (a server transaction's <c>filter</c>, spec 0038 AC-7) the locking read also
    /// requires the row to match it, so Postgres checks it again on the newest version after any wait; a row that does
    /// not match answers <c>db.condition_failed</c> when the caller may change it.
    /// </remarks>
    public async Task<JsonElement> UpdateAsync(RowContext context, RowTable table, Guid id, RowInput input, Selection selection, CancellationToken cancellationToken,
        IReadOnlyList<Condition>? guard = null)
    {
        var parameters = new SqlParameters();
        var idParameter = parameters.Add(table.Id, id);
        var guarded = guard is { Count: > 0 } ? " AND " + RowSql.Where(guard, parameters) : "";
        Guid? oldOwner;
        await using (var command = parameters.Command($"SELECT r.\"owner_id\" FROM {context.SchemaName}.{table.Quoted} AS r WHERE r.\"id\" = {idParameter}{guarded} FOR UPDATE", context.Transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                await reader.DisposeAsync().ConfigureAwait(false);
                throw guarded.Length > 0
                    ? await GuardFailedAsync(context, table, id, RowAction.Update, cancellationToken).ConfigureAwait(false)
                    : await HiddenOrDeniedAsync(context, table, id, "update", cancellationToken).ConfigureAwait(false);
            }

            oldOwner = reader.IsDBNull(0) ? null : reader.GetGuid(0);
        }

        await CheckRelationsAsync(context, table, [input], bulk: false, cancellationToken).ConfigureAwait(false);
        await CheckFilesAsync(context, table, [input], bulk: false, cancellationToken).ConfigureAwait(false);

        var update = new SqlParameters();
        var where = update.Add(table.Id, id);
        var sets = input.Values.Select(v => $"{v.Column.Quoted} = {update.Add(v.Column, v.Value)}").ToList();
        var sql = $"UPDATE {context.SchemaName}.{table.Quoted} AS r SET {string.Join(", ", sets)} WHERE r.\"id\" = {where} RETURNING {RowSql.AllColumns(table, "r")}";
        RowData row;
        await using (var command = update.Command(sql, context.Transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw RowErrors.RowNotFound(table.Name);
            }

            row = RowSql.ReadAll(table, reader);
        }

        var changed = input.SortedKeys;
        var oldOwnerId = oldOwner is { } o ? UserId.From(o) : (UserId?)null;
        await WriteEventsAsync(context, table, RowUpdated.Definition,
            [(new RowUpdated(table.Name, row.ToJson(), changed, oldOwnerId, context.Database.Name, context.Database.Id), id, AuditDiff.Of(
                [("table", table.Name), ("id", id.ToString("D")), ("owner_id", oldOwnerId?.ToString()), ("changed", changed)],
                [("table", table.Name), ("id", id.ToString("D")), ("owner_id", OwnerText(row.Owner)), ("changed", changed)]))],
            cancellationToken).ConfigureAwait(false);

        if (selection.Expansions.Count == 0)
        {
            return row.Project(selection);
        }

        return await GetAsync(context, table, id, selection, cancellationToken).ConfigureAwait(false) ?? RowSql.IdOnly(id);
    }

    /// <summary>Deletes one row, telling a hidden row (<c>404</c>) from a forbidden one (<c>403</c>).</summary>
    public async Task DeleteAsync(RowContext context, RowTable table, Guid id, CancellationToken cancellationToken, IReadOnlyList<Condition>? guard = null)
    {
        var parameters = new SqlParameters();
        var idParameter = parameters.Add(table.Id, id);
        var guarded = guard is { Count: > 0 } ? " AND " + RowSql.Where(guard, parameters) : "";
        var sql = $"DELETE FROM {context.SchemaName}.{table.Quoted} AS r WHERE r.\"id\" = {idParameter}{guarded} RETURNING {RowSql.AllColumns(table, "r")}";
        RowData? row = null;
        await using (var command = parameters.Command(sql, context.Transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                row = RowSql.ReadAll(table, reader);
            }
        }

        if (row is null)
        {
            throw guarded.Length > 0
                ? await GuardFailedAsync(context, table, id, RowAction.Delete, cancellationToken).ConfigureAwait(false)
                : await HiddenOrDeniedAsync(context, table, id, "delete", cancellationToken).ConfigureAwait(false);
        }

        await WriteEventsAsync(context, table, RowDeleted.Definition,
            [(new RowDeleted(table.Name, row.ToJson(), context.Database.Name, context.Database.Id), id, AuditDiff.Of([("table", table.Name), ("id", id.ToString("D")), ("owner_id", OwnerText(row.Owner))], null))],
            cancellationToken).ConfigureAwait(false);

        // Spec 0051, AC-9: the files of on_row_delete: delete columns go to Storage's job in this same transaction, so
        // they are deleted only if the row delete commits, and the job decides each one under the bucket's rules.
        var doomed = table.Columns.Where(c => c.Model.DeletesFileWithRow && c.Model.Bucket is not null && row[c] is Guid)
            .Select(c => new RowFile(c.Model.Bucket!, FileId.From((Guid)row[c]!))).Distinct().ToList();
        if (doomed.Count > 0)
        {
            await context.Transaction.RunAsPlatformAsync((connection, transaction) => files.QueueDeleteAsync(connection, transaction,
                new RowFilesDeletion(context.Project, table.Name, id, doomed, context.Caller.ToRulesCaller(), context.Database.Name), cancellationToken), cancellationToken).ConfigureAwait(false);
        }
    }

    private static List<(string Name, object? Value)> CreatedDiff(RowTable table, RowData row, RowInput input) =>
        [("table", table.Name), ("id", row.Id.ToString("D")), ("owner_id", OwnerText(row.Owner)), ("columns", input.SortedKeys)];

    private static string? OwnerText(Guid? owner) => owner is { } o ? UserId.From(o).ToString() : null;

    // Nothing came back: under rules a row the caller reads but may not change is 403, anything else 404.
    private static async Task<ApiException> HiddenOrDeniedAsync(RowContext context, RowTable table, Guid id, string action, CancellationToken cancellationToken)
    {
        if (context.Caller.Bypass)
        {
            return RowErrors.RowNotFound(table.Name);
        }

        var parameters = new SqlParameters();
        await using var command = parameters.Command($"SELECT 1 FROM {context.SchemaName}.{table.Quoted} WHERE \"id\" = {parameters.Add(table.Id, id)}", context.Transaction);
        var found = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
        return found ? RowErrors.Denied(table.Name, action) : RowErrors.RowNotFound(table.Name);
    }

    // A guarded change touched nothing (spec 0038, AC-7): one unlocked read under the caller's role tells a row the
    // caller cannot read (404) from one it may not change (403, by the evaluator spec 0030 proves equal to the
    // policies) from one that no longer matches the guard (409). Best effort under concurrency; nothing commits anyway.
    private static async Task<ApiException> GuardFailedAsync(RowContext context, RowTable table, Guid id, RowAction action, CancellationToken cancellationToken)
    {
        var parameters = new SqlParameters();
        await using var command = parameters.Command($"SELECT r.\"owner_id\" FROM {context.SchemaName}.{table.Quoted} AS r WHERE r.\"id\" = {parameters.Add(table.Id, id)}", context.Transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return RowErrors.RowNotFound(table.Name);
        }

        var owner = reader.IsDBNull(0) ? (Guid?)null : reader.GetGuid(0);
        var allowed = context.Caller.Bypass || (action == RowAction.Update
            ? table.Rules.CanUpdate(context.Caller, owner, owner)
            : table.Rules.CanDelete(context.Caller, owner));
        return allowed
            ? new ApiException(DatabaseErrors.ConditionFailed, $"The row of {table.Name} no longer matches the step's filter, so nothing changed.")
            : RowErrors.Denied(table.Name, action == RowAction.Update ? "update" : "delete");
    }

    private static async Task<Dictionary<Guid, JsonElement>> ReadByIdsAsync(RowContext context, RowTable table, IReadOnlyList<Guid> ids, Selection selection, CancellationToken cancellationToken)
    {
        var shape = new RowReadShape(context.SchemaName, table, WithId(table, selection, out var added), []);
        var parameters = new SqlParameters();
        var sql = ids.Count == 1
            ? $"{shape.From} WHERE r.\"id\" = {parameters.Add(table.Id, ids[0])}"
            : $"{shape.From} WHERE r.\"id\" = ANY({parameters.AddArray(table.Id, [.. ids.Cast<object>()])})";
        var rows = new Dictionary<Guid, JsonElement>();
        await using var command = parameters.Command(sql, context.Transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var (row, _) = shape.Read(reader);
            var id = Guid.Parse(row.GetProperty(added ?? "id").GetString()!);
            rows[id] = added is null ? row : Without(row, added);
        }

        return rows;
    }

    // The read needs each row's ID to match it up; an ID the request did not select is read under a key no column can
    // have (a name never passes the name rule with a leading dot) and dropped again.
    private static Selection WithId(RowTable table, Selection selection, out string? added)
    {
        if (selection.Fields.Any(f => f.Column.IsId))
        {
            added = selection.Fields.First(f => f.Column.IsId).Key;
            added = added == "id" ? null : added;
            return selection;
        }

        added = ".id";
        return selection with { Fields = [.. selection.Fields, new SelectedField(".id", table.Id)] };
    }

    private static JsonElement Without(JsonElement row, string key) => RowSql.Json(writer =>
    {
        writer.WriteStartObject();
        foreach (var property in row.EnumerateObject().Where(p => p.Name != key))
        {
            property.WriteTo(writer);
        }

        writer.WriteEndObject();
    });

    // Every relation value must name a row of its target that the caller can read (under rules) or that exists (under
    // bypass), checked with one statement per relation column, under the caller's role (spec 0030's handed check).
    private static async Task CheckRelationsAsync(RowContext context, RowTable table, IReadOnlyList<RowInput> inputs, bool bulk, CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        foreach (var column in table.Columns.Where(c => c.IsRelation))
        {
            // A row this transaction created skips the readability check (spec 0038, AC-6): the caller made it.
            var values = inputs.Select((input, i) => (Index: i, Value: input.ValueOf(column) as Guid?))
                .Where(v => v.Value is { } value && !context.Created.Contains(value)).ToList();
            if (values.Count == 0)
            {
                continue;
            }

            var target = context.Schema.Find(column.Model.References!) ?? throw new ApiException(DatabaseErrors.SchemaChanged, $"The table {table.Name} changed during the request.");
            var distinct = values.Select(v => v.Value!.Value).Distinct().ToList();
            var parameters = new SqlParameters();
            var found = new HashSet<Guid>();
            await using (var command = parameters.Command(
                $"SELECT \"id\" FROM {context.SchemaName}.{target.Quoted} WHERE \"id\" = ANY({parameters.AddArray(target.Id, [.. distinct.Cast<object>()])})", context.Transaction))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    found.Add(reader.GetGuid(0));
                }
            }

            foreach (var (index, value) in values.Where(v => !found.Contains(v.Value!.Value)))
            {
                if (errors.Count < RowBody.MaxErrors)
                {
                    errors.Add(new FieldError("body", bulk ? $"rows[{index}].{column.Name}" : column.Name, "not_found",
                        $"No row of {target.Name} has the ID {value!.Value:D}, or you may not read it."));
                }
            }
        }

        if (errors.Count > 0)
        {
            throw new ApiException(DatabaseErrors.RelationNotFound,
                errors.Count == 1 ? "A related row does not exist." : $"{errors.Count} related rows do not exist.", errors: errors);
        }
    }

    // Spec 0051, AC-4: every sent file ID must name a file of the column's bucket that the caller may read (any that
    // exists, under bypass). Storage decides, one call per bucket, in its own short read; a missing, hidden, other
    // bucket and other project file all answer the same not_found.
    private async Task CheckFilesAsync(RowContext context, RowTable table, IReadOnlyList<RowInput> inputs, bool bulk, CancellationToken cancellationToken)
    {
        var sent = table.Columns.Where(c => c.Kind == ValueKind.File)
            .SelectMany(column => inputs.Select((input, i) => (Column: column, Index: i, Value: input.ValueOf(column) as Guid?)))
            .Where(v => v.Value is not null)
            .ToList();
        if (sent.Count == 0)
        {
            return;
        }

        var readable = new Dictionary<string, IReadOnlySet<FileId>>(StringComparer.Ordinal);
        var caller = context.Caller.ToRulesCaller();
        foreach (var group in sent.Where(v => v.Column.Model.Bucket is not null).GroupBy(v => v.Column.Model.Bucket!, StringComparer.Ordinal))
        {
            readable[group.Key] = await files.FindReadableAsync(context.Project, caller, group.Key,
                [.. group.Select(v => FileId.From(v.Value!.Value)).Distinct()], cancellationToken).ConfigureAwait(false);
        }

        var errors = new List<FieldError>();
        foreach (var (column, index, value) in sent)
        {
            var id = FileId.From(value!.Value);
            if (column.Model.Bucket is { } bucket && readable[bucket].Contains(id))
            {
                continue;
            }

            if (errors.Count < RowBody.MaxErrors)
            {
                errors.Add(new FieldError("body", bulk ? $"rows[{index}].{column.Name}" : column.Name, "not_found",
                    $"The column's bucket has no file {id}, or you may not read it."));
            }
        }

        if (errors.Count > 0)
        {
            throw new ApiException(DatabaseErrors.FileNotFound,
                errors.Count == 1 ? "A file does not exist." : $"{errors.Count} files do not exist.", errors: errors);
        }
    }

    // One statement with no table access gives the transaction time and Postgres's own text for every decimal and json
    // value the new rows hold (sent or defaulted), so the event row equals what a read answers (spec 0032, "SQL").
    private static async Task<(DateTimeOffset Now, Dictionary<(ValueKind, string), string> Canonical)> CanonicalAsync(RowContext context, RowTable table,
        IReadOnlyList<RowInput> inputs, CancellationToken cancellationToken)
    {
        var decimals = new HashSet<string>(StringComparer.Ordinal);
        var jsons = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in table.Columns.Where(c => c.Kind is ValueKind.Decimal or ValueKind.Json))
        {
            var target = column.Kind == ValueKind.Decimal ? decimals : jsons;
            foreach (var input in inputs)
            {
                if (input.Holds(column))
                {
                    if (input.ValueOf(column) is string value)
                    {
                        target.Add(value);
                    }
                }
                else if (DefaultText(column) is { } fallback)
                {
                    target.Add(fallback);
                }
            }
        }

        const string Sql = """
            SELECT now(),
                   ARRAY(SELECT u.v::numeric::text FROM unnest($1::text[]) WITH ORDINALITY AS u(v, n) ORDER BY u.n),
                   ARRAY(SELECT u.v::jsonb::text FROM unnest($2::text[]) WITH ORDINALITY AS u(v, n) ORDER BY u.n)
            """;
        var decimalList = decimals.ToArray();
        var jsonList = jsons.ToArray();
        await using var command = new NpgsqlCommand(Sql, context.Transaction.Connection, context.Transaction.Transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = decimalList, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = jsonList, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var now = new DateTimeOffset(DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(0), DateTimeKind.Utc));
        var canonical = new Dictionary<(ValueKind, string), string>();
        var decimalTexts = reader.GetFieldValue<string[]>(1);
        var jsonTexts = reader.GetFieldValue<string[]>(2);
        for (var i = 0; i < decimalList.Length; i++)
        {
            canonical[(ValueKind.Decimal, decimalList[i])] = decimalTexts[i];
        }

        for (var i = 0; i < jsonList.Length; i++)
        {
            canonical[(ValueKind.Json, jsonList[i])] = jsonTexts[i];
        }

        return (now, canonical);
    }

    // A decimal or json default as the text the canonicalizing statement takes.
    private static string? DefaultText(RowColumn column) => column.Model.Default is { } value
        ? column.Kind == ValueKind.Decimal ? value.GetString() : JsonSerializer.Serialize(value)
        : null;

    private static async Task InsertAsync(RowContext context, RowTable table, IReadOnlyList<RowInput> inputs, List<Guid> ids, List<Guid?> owners,
        CancellationToken cancellationToken)
    {
        var ownerColumn = table.Find("owner_id")!;
        var sent = table.Columns.Where(c => !c.IsOwner && inputs.Any(i => i.Holds(c))).ToList();
        var perRow = Math.Max(1, RowSql.MaxParameters / (2 + sent.Count));
        var columns = string.Join(", ", SystemInsertColumns.Concat(sent.Select(c => c.Quoted)));
        for (var start = 0; start < inputs.Count; start += perRow)
        {
            var parameters = new SqlParameters();
            var rows = new List<string>();
            for (var i = start; i < Math.Min(inputs.Count, start + perRow); i++)
            {
                var cells = new List<string> { parameters.Add(table.Id, ids[i]), parameters.Add(ownerColumn, owners[i]) };
                cells.AddRange(sent.Select(c => inputs[i].Holds(c) ? parameters.Add(c, inputs[i].ValueOf(c)) : "DEFAULT"));
                rows.Add("(" + string.Join(", ", cells) + ")");
            }

            // No RETURNING: under rules it would need read on the new row too (spec 0030).
            await using var command = parameters.Command($"INSERT INTO {context.SchemaName}.{table.Quoted} ({columns}) VALUES {string.Join(", ", rows)}", context.Transaction);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static RowData Build(RowTable table, RowInput input, Guid id, Guid? owner, DateTimeOffset now, Dictionary<(ValueKind, string), string> canonical)
    {
        var values = new Dictionary<RowColumn, object?>();
        foreach (var column in table.Columns)
        {
            values[column] = column.Name switch
            {
                "id" when column.Model.System => id,
                "created_at" or "updated_at" when column.Model.System => now,
                "owner_id" when column.Model.System => owner,
                _ when input.Holds(column) => Canonical(column, input.ValueOf(column), canonical),
                _ => Canonical(column, DefaultOf(column, now), canonical),
            };
        }

        return new RowData(table, values);
    }

    private static object? Canonical(RowColumn column, object? value, Dictionary<(ValueKind, string), string> canonical) =>
        value is string text && column.Kind is ValueKind.Decimal or ValueKind.Json ? canonical[(column.Kind, text)] : value;

    private static object? DefaultOf(RowColumn column, DateTimeOffset now)
    {
        if (column.Model.Default is not { } value)
        {
            return null;
        }

        return column.Kind switch
        {
            ValueKind.Text or ValueKind.Enum or ValueKind.Decimal => value.GetString(),
            ValueKind.Integer => value.GetInt64(),
            ValueKind.Boolean => value.GetBoolean(),
            ValueKind.Datetime when value.GetString() == DefaultValues.Now => now,
            ValueKind.Datetime => DateTimeOffset.Parse(value.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.None).ToUniversalTime(),
            ValueKind.Json => JsonSerializer.Serialize(value),
            _ => null,
        };
    }

    private async Task WriteEventsAsync<T>(RowContext context, RowTable table, EventDefinition<T> definition, IReadOnlyList<(T Payload, Guid Id, JsonElement Diff)> changes,
        CancellationToken cancellationToken)
    {
        await context.Transaction.RunAsPlatformAsync(async (connection, transaction) =>
        {
            await outbox.WriteManyAsync(connection, transaction, definition, context.Organization, context.Project,
                [.. changes.Select(c => ((string?)$"{context.Database.Name}.{table.Name}", c.Payload))], context.Now, context.Anonymous, cancellationToken).ConfigureAwait(false);
            await audit.WriteManyAsync(connection, transaction,
                [.. changes.Select(c => new AuditEntry(definition.Type, AuditTarget, c.Id.ToString("D"), c.Diff, context.Organization, context.Project, context.Now, context.Anonymous))],
                cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }
}
