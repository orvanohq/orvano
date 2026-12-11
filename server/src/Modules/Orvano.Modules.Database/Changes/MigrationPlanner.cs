using System.Text.Json;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Database.Changes;

/// <summary>Where a plan's statements run: the project's schema and its <c>api</c> role (spec 0005).</summary>
/// <param name="Schema">The project schema, <c>prj_…</c>.</param>
/// <param name="ApiRole">The project's <c>api</c> role, granted every new table.</param>
/// <param name="Buckets">The project's bucket names a file column may name, from <c>IFileReferences.FindBucketsAsync</c>
/// (spec 0051, AC-2); <c>null</c> means none exist.</param>
internal sealed record PlanTarget(string Schema, string ApiRole, IReadOnlySet<string>? Buckets = null);

/// <summary>One warning of a plan (spec 0028, "Warnings and confirmation").</summary>
/// <param name="Operation">The position of the operation it is about, from 0.</param>
/// <param name="Kind"><c>destructive</c>, <c>breaking</c>, <c>may_fail</c>, <c>locks</c> or <c>exposes</c> (spec 0030).</param>
/// <param name="Target">The table, <c>table.column</c> or index it is about.</param>
/// <param name="Message">What could go wrong, for people.</param>
internal sealed record MigrationWarning(int Operation, string Kind, string Target, string Message);

/// <summary>What a plan produces from the operations and the current schema.</summary>
/// <param name="Operations">The operations, normalized: defaults filled in, defaults in their stored form.</param>
/// <param name="Statements">The SQL, in run order.</param>
/// <param name="Warnings">The warnings, in operation order.</param>
/// <param name="Confirm">The names a drop needs, sorted.</param>
/// <param name="Tables">The table names the operations touch, sorted.</param>
/// <param name="Document">The schema as it will be once the plan is applied.</param>
internal sealed record PlanResult(
    IReadOnlyList<MigrationOperation> Operations,
    IReadOnlyList<string> Statements,
    IReadOnlyList<MigrationWarning> Warnings,
    IReadOnlyList<string> Confirm,
    IReadOnlyList<string> Tables,
    SchemaDocument Document);

/// <summary>
/// Turns operations plus the current schema document into SQL, warnings and the next document (spec 0028, "Operations",
/// "Generated names", "Warnings and confirmation"). Pure: it reads nothing and touches no database, so planning never
/// locks a table, and apply can plan again on the locked document and compare. Operations are checked in order against
/// a working copy, so a later operation sees an earlier one.
/// </summary>
internal static class MigrationPlanner
{
    public const int MaxTables = 500;
    public const int MaxColumns = 100;
    public const int MaxIndexes = 32;
    public const int MaxSqlCharacters = 200_000;

    private const string Destructive = "destructive";
    private const string Breaking = "breaking";
    private const string MayFail = "may_fail";
    private const string Locks = "locks";
    private const string Exposes = "exposes";

    /// <summary>Plans already shape checked operations. Answers the plan, or every schema error (up to 100).</summary>
    public static (PlanResult? Plan, IReadOnlyList<FieldError> Errors) Plan(SchemaDocument document, IReadOnlyList<MigrationOperation> operations, PlanTarget target)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentNullException.ThrowIfNull(target);
        var run = new Run(document, target);
        for (var i = 0; i < operations.Count && run.Errors.Count < OperationValidator.MaxErrors; i++)
        {
            run.Apply(i, operations[i]);
        }

        if (run.Errors.Count == 0 && run.Statements.Sum(s => s.Length) > MaxSqlCharacters)
        {
            run.Errors.Add(new FieldError("body", "operations", "limit_reached",
                $"The migration's SQL would be longer than {MaxSqlCharacters} characters. Split it into smaller migrations."));
        }

        if (run.Errors.Count > 0)
        {
            return (null, run.Errors.Count > OperationValidator.MaxErrors ? run.Errors.GetRange(0, OperationValidator.MaxErrors) : run.Errors);
        }

        return (run.Result(), []);
    }

    private sealed class WorkTable(int key, string name, bool isNew, List<ColumnModel> columns, List<IndexModel> indexes, PermissionRules rules)
    {
        public PermissionRules Rules { get; set; } = rules;

        public int Key { get; } = key;

        public string Name { get; set; } = name;

        public bool IsNew { get; } = isNew;

        public List<ColumnModel> Columns { get; } = columns;

        public List<IndexModel> Indexes { get; } = indexes;

        public ColumnModel? Column(string name) => Columns.FirstOrDefault(c => c.Name == name);

        public int ColumnIndex(string name) => Columns.FindIndex(c => c.Name == name);

        /// <summary>The names in the schema wide relation namespace this table holds: itself, its primary key, its indexes.</summary>
        public IEnumerable<string> RelationNames() => [Name, SqlText.PrimaryKeyName(Name), .. Indexes.Select(i => i.Name)];

        /// <summary>The constraint names on this table: the primary key, each foreign key and each enum check.</summary>
        public IEnumerable<string> ConstraintNames() =>
        [
            SqlText.PrimaryKeyName(Name),
            .. Columns.Where(c => c.Type == ColumnType.Relation).Select(c => SqlText.ForeignKeyName(Name, c.Name)),
            .. Columns.Where(c => c.Type == ColumnType.Enum).Select(c => SqlText.EnumCheckName(Name, c.Name)),
        ];
    }

    private sealed class Run
    {
        private readonly PlanTarget _target;
        private readonly List<WorkTable> _tables;
        private readonly List<MigrationOperation> _normalized = [];
        private readonly List<MigrationWarning> _warnings = [];
        private readonly List<(int TableKey, string Name, bool IsTable)> _confirm = [];
        private readonly HashSet<int> _dropped = [];
        private readonly HashSet<int> _locked = [];
        private readonly SortedSet<string> _touched = new(StringComparer.Ordinal);
        private bool _functions;
        private int _nextKey;

        public Run(SchemaDocument document, PlanTarget target)
        {
            _target = target;
            _tables = [.. document.Tables.Select(t => new WorkTable(_nextKey++, t.Name, false, [.. t.Columns], [.. t.Indexes], t.Rules.ToPermissionRules()))];
        }

        public List<FieldError> Errors { get; } = [];

        public List<string> Statements { get; } = [];

        public PlanResult Result()
        {
            var confirm = _confirm
                .Where(c => c.IsTable || !_dropped.Contains(c.TableKey))
                .Select(c => c.Name)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            var document = new SchemaDocument([.. _tables
                .OrderBy(t => t.Name, StringComparer.Ordinal)
                .Select(t => new TableModel(t.Name, [.. t.Columns], [.. t.Indexes.OrderBy(i => i.Name, StringComparer.Ordinal)], TableRules.From(t.Rules)))]);
            return new PlanResult(_normalized, Statements, _warnings, confirm, [.. _touched], document);
        }

        public void Apply(int position, MigrationOperation operation)
        {
            var path = $"operations[{position}]";
            var errorsBefore = Errors.Count;
            var normalized = operation;
            switch (operation.Type)
            {
                case OperationTypes.CreateTable:
                    CreateTable(path, operation.Table!);
                    break;
                case OperationTypes.RenameTable:
                    RenameTable(position, path, operation.Table!, operation.NewName!);
                    break;
                case OperationTypes.DropTable:
                    DropTable(position, path, operation.Table!);
                    break;
                case OperationTypes.AddColumn:
                    normalized = AddColumn(position, path, operation);
                    break;
                case OperationTypes.RenameColumn:
                    RenameColumn(position, path, operation.Table!, operation.Column!, operation.NewName!);
                    break;
                case OperationTypes.AlterColumn:
                    normalized = AlterColumn(position, path, operation);
                    break;
                case OperationTypes.DropColumn:
                    DropColumn(position, path, operation.Table!, operation.Column!);
                    break;
                case OperationTypes.CreateIndex:
                    normalized = CreateIndex(position, path, operation);
                    break;
                case OperationTypes.DropIndex:
                    DropIndex(position, path, operation.Table!, operation.Index!);
                    break;
                case OperationTypes.SetRules:
                    normalized = SetRules(position, path, operation);
                    break;
                default:
                    throw new InvalidOperationException($"The operation type '{operation.Type}' reached the planner unchecked.");
            }

            if (Errors.Count == errorsBefore)
            {
                _normalized.Add(normalized);
                _touched.Add(operation.Table!);
                if (operation.Type == OperationTypes.RenameTable)
                {
                    _touched.Add(operation.NewName!);
                }
            }
        }

        private void CreateTable(string path, string name)
        {
            if (Find(name) is not null)
            {
                Error(path + ".table", "table_exists", $"The table {name} already exists.");
                return;
            }

            var primaryKey = SqlText.PrimaryKeyName(name);
            var ownerIndex = SqlText.IndexName(name, ["owner_id"], unique: false);
            foreach (var generated in new[] { name, primaryKey, ownerIndex })
            {
                if (Taken(generated, except: null))
                {
                    Error(path + ".table", "name_conflict", $"The name {generated}, which this table needs, already names a table or index. Choose another table name.");
                    return;
                }
            }

            if (_tables.Count >= MaxTables)
            {
                Error(path + ".table", "limit_reached", $"A project holds at most {MaxTables} tables.");
                return;
            }

            var table = new WorkTable(_nextKey++, name, true, [.. SystemColumns()], [new IndexModel(ownerIndex, ["owner_id"], false, true)], PermissionRules.Empty);
            _tables.Add(table);
            if (!_functions)
            {
                _functions = true;
                Statements.Add(UuidFunction());
                Statements.Add(UpdatedAtFunction());
            }

            var qualified = Q(name);
            Statements.Add($"CREATE TABLE {qualified} (\"id\" uuid NOT NULL DEFAULT {Q("orvano_uuid_v7")}(), "
                + "\"created_at\" timestamptz NOT NULL DEFAULT now(), \"updated_at\" timestamptz NOT NULL DEFAULT now(), "
                + $"\"owner_id\" uuid, CONSTRAINT {SqlText.Quote(primaryKey)} PRIMARY KEY (\"id\"))");
            Statements.Add($"CREATE TRIGGER \"orvano_updated_at\" BEFORE UPDATE ON {qualified} FOR EACH ROW EXECUTE FUNCTION {Q("orvano_set_updated_at")}()");
            Statements.Add($"CREATE INDEX {SqlText.Quote(ownerIndex)} ON {qualified} (\"owner_id\") WHERE \"owner_id\" IS NOT NULL");
            Statements.Add($"ALTER TABLE {qualified} ENABLE ROW LEVEL SECURITY");
            Statements.Add($"GRANT SELECT, INSERT, UPDATE, DELETE ON {qualified} TO {SqlText.Quote(_target.ApiRole)}");
        }

        private void RenameTable(int position, string path, string name, string newName)
        {
            var table = Find(name);
            if (table is null)
            {
                Error(path + ".table", "table_not_found", $"There is no table {name}.");
                return;
            }

            if (Find(newName) is not null)
            {
                Error(path + ".new_name", "table_exists", $"The table {newName} already exists.");
                return;
            }

            var oldPrimaryKey = SqlText.PrimaryKeyName(name);
            var newPrimaryKey = SqlText.PrimaryKeyName(newName);
            var indexes = table.Indexes.Select(i => (Old: i.Name, New: SqlText.IndexName(newName, i.Columns, i.Unique))).ToList();
            foreach (var generated in new[] { newName, newPrimaryKey }.Concat(indexes.Select(i => i.New)))
            {
                if (Taken(generated, except: table))
                {
                    Error(path + ".new_name", "name_conflict", $"The name {generated}, which the renamed table needs, already names a table or index.");
                    return;
                }
            }

            Lock(position, table);
            var constraints = new List<(string Old, string New)>();
            foreach (var column in table.Columns)
            {
                if (column.Type == ColumnType.Relation)
                {
                    constraints.Add((SqlText.ForeignKeyName(name, column.Name), SqlText.ForeignKeyName(newName, column.Name)));
                }
                else if (column.Type == ColumnType.Enum)
                {
                    constraints.Add((SqlText.EnumCheckName(name, column.Name), SqlText.EnumCheckName(newName, column.Name)));
                }
            }

            Statements.Add($"ALTER TABLE {Q(name)} RENAME TO {SqlText.Quote(newName)}");
            if (oldPrimaryKey != newPrimaryKey)
            {
                Statements.Add($"ALTER TABLE {Q(newName)} RENAME CONSTRAINT {SqlText.Quote(oldPrimaryKey)} TO {SqlText.Quote(newPrimaryKey)}");
            }

            foreach (var (oldIndex, newIndex) in indexes.Where(i => i.Old != i.New))
            {
                Statements.Add($"ALTER INDEX {Q(oldIndex)} RENAME TO {SqlText.Quote(newIndex)}");
            }

            foreach (var (oldConstraint, newConstraint) in constraints.Where(c => c.Old != c.New))
            {
                Statements.Add($"ALTER TABLE {Q(newName)} RENAME CONSTRAINT {SqlText.Quote(oldConstraint)} TO {SqlText.Quote(newConstraint)}");
            }

            table.Name = newName;
            for (var i = 0; i < table.Indexes.Count; i++)
            {
                table.Indexes[i] = table.Indexes[i] with { Name = indexes[i].New };
            }

            foreach (var other in _tables)
            {
                for (var i = 0; i < other.Columns.Count; i++)
                {
                    if (other.Columns[i].References == name)
                    {
                        other.Columns[i] = other.Columns[i] with { References = newName };
                    }
                }
            }

            if (!table.IsNew)
            {
                Warn(position, Breaking, name, $"Apps and queries that use the table {name} break; it is called {newName} now.");
            }
        }

        private void DropTable(int position, string path, string name)
        {
            var table = Find(name);
            if (table is null)
            {
                Error(path + ".table", "table_not_found", $"There is no table {name}.");
                return;
            }

            var pointing = _tables
                .Where(t => t != table)
                .SelectMany(t => t.Columns.Where(c => c.References == name).Select(c => $"{t.Name}.{c.Name}"))
                .ToList();
            if (pointing.Count > 0)
            {
                Error(path + ".table", "referenced", $"{string.Join(", ", pointing)} still point at {name}. Drop those columns or tables earlier in this migration.");
                return;
            }

            _tables.Remove(table);
            _dropped.Add(table.Key);
            Statements.Add($"DROP TABLE {Q(name)}");
            if (!table.IsNew)
            {
                _confirm.Add((table.Key, name, true));
                Warn(position, Destructive, name, $"Drops the table {name} and every row in it.");
            }
        }

        private MigrationOperation AddColumn(int position, string path, MigrationOperation operation)
        {
            var name = operation.Table!;
            var columnName = operation.Column!;
            var table = Find(name);
            if (table is null)
            {
                Error(path + ".table", "table_not_found", $"There is no table {name}.");
                return operation;
            }

            if (table.Column(columnName) is not null)
            {
                Error(path + ".column", "column_exists", $"The table {name} already has a column {columnName}.");
                return operation;
            }

            if (table.Columns.Count(c => !c.System) >= MaxColumns)
            {
                Error(path + ".column", "limit_reached", $"A table holds at most {MaxColumns} columns besides id, created_at, updated_at and owner_id.");
                return operation;
            }

            if (!ColumnTypes.TryParse(operation.ColumnType, out var type))
            {
                throw new InvalidOperationException("An add_column reached the planner with an unchecked column_type.");
            }

            var required = operation.Required ?? false;
            var unique = operation.Unique ?? false;
            OnDelete? onDelete = null;
            if (type == ColumnType.Relation)
            {
                onDelete = ColumnTypes.TryParseOnDelete(operation.OnDelete ?? "restrict", out var parsed)
                    ? parsed
                    : throw new InvalidOperationException("An add_column reached the planner with an unchecked on_delete.");
                if (operation.References != name && Find(operation.References!) is null)
                {
                    Error(path + ".references", "relation_target_not_found", $"There is no table {operation.References} to point at.");
                    return operation;
                }

                if (onDelete == OnDelete.SetNull && required)
                {
                    Error(path + ".on_delete", "required_set_null", "A required column cannot be cleared when the row it points at is deleted. Use restrict or cascade, or make it optional.");
                    return operation;
                }
            }

            OnRowDelete? onRowDelete = null;
            if (type == ColumnType.File)
            {
                onRowDelete = ColumnTypes.TryParseOnRowDelete(operation.OnRowDelete ?? "keep", out var parsedOnRowDelete)
                    ? parsedOnRowDelete
                    : throw new InvalidOperationException("An add_column reached the planner with an unchecked on_row_delete.");
                if (!BucketExists(operation.Bucket))
                {
                    Error(path + ".bucket", "bucket_not_found", $"There is no bucket {operation.Bucket} in this project. Create it first.");
                    return operation;
                }
            }

            JsonElement? value = null;
            if (operation.Default is { } sent)
            {
                DefaultValues.TryParse(type, sent, out var canonical, out _, out _);
                value = canonical;
                if (type == ColumnType.Enum && !operation.Values!.Contains(canonical.GetString()!, StringComparer.Ordinal))
                {
                    Error(path + ".default", "default_not_in_values", "An enum's default must be one of its values.");
                    return operation;
                }
            }

            if (unique && type == ColumnType.Json)
            {
                Error(path + ".unique", "not_indexable", "A json column cannot be in an index.");
                return operation;
            }

            var newIndexes = new List<IndexModel>();
            if (type == ColumnType.Relation)
            {
                newIndexes.Add(new IndexModel(SqlText.IndexName(name, [columnName], false), [columnName], false, true));
            }

            if (unique)
            {
                newIndexes.Add(new IndexModel(SqlText.IndexName(name, [columnName], true), [columnName], true, false));
            }

            foreach (var index in newIndexes)
            {
                if (Taken(index.Name, except: null))
                {
                    Error(path + ".column", "name_conflict", $"The index name {index.Name}, which this column needs, already names a table or index.");
                    return operation;
                }
            }

            var constraint = type switch
            {
                ColumnType.Relation => SqlText.ForeignKeyName(name, columnName),
                ColumnType.Enum => SqlText.EnumCheckName(name, columnName),
                _ => null,
            };
            if (constraint is not null && table.ConstraintNames().Contains(constraint, StringComparer.Ordinal))
            {
                Error(path + ".column", "name_conflict", $"The constraint name {constraint}, which this column needs, is already used on {name}.");
                return operation;
            }

            if (table.Indexes.Count + newIndexes.Count > MaxIndexes)
            {
                Error(path + ".column", "limit_reached", $"A table holds at most {MaxIndexes} indexes.");
                return operation;
            }

            Lock(position, table);
            var column = new ColumnModel(columnName, type, required, value, type == ColumnType.Enum ? [.. operation.Values!] : null,
                type == ColumnType.Relation ? operation.References : null, onDelete, false,
                type == ColumnType.File ? operation.Bucket : null, onRowDelete);
            table.Columns.Add(column);
            table.Indexes.AddRange(newIndexes);

            var qualified = Q(name);
            var definition = $"{SqlText.Quote(columnName)} {ColumnTypes.SqlType(type)}"
                + (required ? " NOT NULL" : "")
                + (value is { } literal ? " DEFAULT " + DefaultValues.Literal(type, literal) : "");
            Statements.Add($"ALTER TABLE {qualified} ADD COLUMN {definition}");
            if (type == ColumnType.Enum)
            {
                Statements.Add(EnumCheck(name, columnName, column.Values!));
            }
            else if (type == ColumnType.Relation)
            {
                Statements.Add(ForeignKey(name, columnName, column.References!, onDelete!.Value));
            }

            foreach (var index in newIndexes)
            {
                Statements.Add(CreateIndexSql(name, index));
            }

            if (!table.IsNew)
            {
                var target = $"{name}.{columnName}";
                if (required && value is null)
                {
                    Warn(position, MayFail, target, $"Fails if {name} holds any row: {columnName} is required and has no default.");
                }

                if (type == ColumnType.Relation)
                {
                    Warn(position, MayFail, target, $"Adds a foreign key from {target} to {column.References}.");
                }

                if (unique)
                {
                    Warn(position, MayFail, target, $"Fails if {name} holds two rows with the same {columnName}.");
                }
            }

            return operation with
            {
                Required = required,
                Unique = unique,
                Default = value,
                OnDelete = onDelete?.ToName(),
                OnRowDelete = onRowDelete?.ToName(),
            };
        }

        private bool BucketExists(string? bucket) => bucket is not null && _target.Buckets is { } buckets && buckets.Contains(bucket);

        private void RenameColumn(int position, string path, string name, string columnName, string newName)
        {
            var (table, column) = FindColumn(path, name, columnName);
            if (table is null || column is null)
            {
                return;
            }

            if (column.System)
            {
                Error(path + ".column", "system_column", $"Orvano made {columnName}; it cannot be renamed.");
                return;
            }

            if (table.Column(newName) is not null)
            {
                Error(path + ".new_name", "column_exists", $"The table {name} already has a column {newName}.");
                return;
            }

            var indexes = table.Indexes
                .Select((index, i) => (Position: i, Old: index.Name, Columns: index.Columns.Select(c => c == columnName ? newName : c).ToList(), index.Unique))
                .Where(i => i.Columns.Contains(newName))
                .Select(i => (i.Position, i.Old, New: SqlText.IndexName(name, i.Columns, i.Unique), i.Columns))
                .ToList();
            var renamedNames = indexes.Select(i => i.Old).ToHashSet(StringComparer.Ordinal);
            foreach (var (_, oldIndex, newIndex, _) in indexes.Where(i => i.Old != i.New))
            {
                if (Taken(newIndex, except: null) && !renamedNames.Contains(newIndex))
                {
                    Error(path + ".new_name", "name_conflict", $"The index name {newIndex}, which the renamed column needs, already names a table or index.");
                    return;
                }
            }

            string? oldConstraint = null;
            string? newConstraint = null;
            if (column.Type == ColumnType.Relation)
            {
                (oldConstraint, newConstraint) = (SqlText.ForeignKeyName(name, columnName), SqlText.ForeignKeyName(name, newName));
            }
            else if (column.Type == ColumnType.Enum)
            {
                (oldConstraint, newConstraint) = (SqlText.EnumCheckName(name, columnName), SqlText.EnumCheckName(name, newName));
            }

            if (newConstraint is not null && newConstraint != oldConstraint && table.ConstraintNames().Contains(newConstraint, StringComparer.Ordinal))
            {
                Error(path + ".new_name", "name_conflict", $"The constraint name {newConstraint}, which the renamed column needs, is already used on {name}.");
                return;
            }

            Lock(position, table);
            Statements.Add($"ALTER TABLE {Q(name)} RENAME COLUMN {SqlText.Quote(columnName)} TO {SqlText.Quote(newName)}");
            foreach (var (_, oldIndex, newIndex, _) in indexes.Where(i => i.Old != i.New))
            {
                Statements.Add($"ALTER INDEX {Q(oldIndex)} RENAME TO {SqlText.Quote(newIndex)}");
            }

            if (oldConstraint is not null && oldConstraint != newConstraint)
            {
                Statements.Add($"ALTER TABLE {Q(name)} RENAME CONSTRAINT {SqlText.Quote(oldConstraint)} TO {SqlText.Quote(newConstraint!)}");
            }

            table.Columns[table.ColumnIndex(columnName)] = column with { Name = newName };
            foreach (var (position2, _, newIndex, columns) in indexes)
            {
                table.Indexes[position2] = table.Indexes[position2] with { Name = newIndex, Columns = columns };
            }

            if (!table.IsNew)
            {
                Warn(position, Breaking, $"{name}.{columnName}", $"Apps and queries that use {name}.{columnName} break; it is called {newName} now.");
            }
        }

        private MigrationOperation AlterColumn(int position, string path, MigrationOperation operation)
        {
            var name = operation.Table!;
            var columnName = operation.Column!;
            var (table, column) = FindColumn(path, name, columnName);
            if (table is null || column is null)
            {
                return operation;
            }

            if (column.System)
            {
                Error(path + ".column", "system_column", $"Orvano made {columnName}; it cannot be changed.");
                return operation;
            }

            var failed = false;
            if (operation.Values is not null && column.Type != ColumnType.Enum)
            {
                Error(path + ".values", "invalid", $"{name}.{columnName} is a {column.Type.ToName()} column; only an enum column takes values.");
                failed = true;
            }

            if (operation.OnDelete is not null && column.Type != ColumnType.Relation)
            {
                Error(path + ".on_delete", "invalid", $"{name}.{columnName} is a {column.Type.ToName()} column; only a relation column takes on_delete.");
                failed = true;
            }

            if (operation.Bucket is not null && column.Type != ColumnType.File)
            {
                Error(path + ".bucket", "invalid", $"{name}.{columnName} is a {column.Type.ToName()} column; only a file column takes a bucket.");
                failed = true;
            }
            else if (operation.Bucket is not null && operation.Bucket != column.Bucket && !BucketExists(operation.Bucket))
            {
                Error(path + ".bucket", "bucket_not_found", $"There is no bucket {operation.Bucket} in this project. Create it first.");
                failed = true;
            }

            if (operation.OnRowDelete is not null && column.Type != ColumnType.File)
            {
                Error(path + ".on_row_delete", "invalid", $"{name}.{columnName} is a {column.Type.ToName()} column; only a file column takes on_row_delete.");
                failed = true;
            }

            JsonElement? sentDefault = null;
            if (operation.Default is { } sent)
            {
                if (column.Type is ColumnType.File or ColumnType.Relation)
                {
                    Error(path + ".default", "invalid", "File and relation columns take no default.");
                    failed = true;
                }
                else if (!DefaultValues.TryParse(column.Type, sent, out var canonical, out var code, out var detail))
                {
                    Error(path + ".default", code, detail);
                    failed = true;
                }
                else
                {
                    sentDefault = canonical;
                }
            }

            if (failed)
            {
                return operation;
            }

            var required = operation.Required ?? column.Required;
            IReadOnlyList<string>? values = operation.Values is { } sentValues ? [.. sentValues] : column.Values;
            var value = operation.DropDefault == true ? null : sentDefault ?? column.Default;
            OnDelete? onDelete = column.OnDelete;
            if (operation.OnDelete is not null && ColumnTypes.TryParseOnDelete(operation.OnDelete, out var parsedOnDelete))
            {
                onDelete = parsedOnDelete;
            }

            if (column.Type == ColumnType.Enum && value is { } enumDefault && !values!.Contains(enumDefault.GetString()!, StringComparer.Ordinal))
            {
                Error(path + (operation.Default is not null ? ".default" : ".values"), "default_not_in_values", "An enum's default must be one of its values.");
                return operation;
            }

            if (column.Type == ColumnType.Relation && onDelete == OnDelete.SetNull && required)
            {
                Error(path + (operation.Required is not null ? ".required" : ".on_delete"), "required_set_null",
                    "A required column cannot be cleared when the row it points at is deleted. Use restrict or cascade, or keep it optional.");
                return operation;
            }

            var valuesChanged = column.Type == ColumnType.Enum && !values!.SequenceEqual(column.Values!, StringComparer.Ordinal);
            var onDeleteChanged = column.Type == ColumnType.Relation && onDelete != column.OnDelete;
            var defaultChanged = !SameJson(value, column.Default);
            var requiredChanged = required != column.Required;
            var bucket = operation.Bucket ?? column.Bucket;
            var onRowDelete = column.OnRowDelete;
            if (operation.OnRowDelete is not null && ColumnTypes.TryParseOnRowDelete(operation.OnRowDelete, out var parsedOnRowDelete))
            {
                onRowDelete = parsedOnRowDelete;
            }

            var bucketChanged = column.Type == ColumnType.File && bucket != column.Bucket;
            var onRowDeleteChanged = column.Type == ColumnType.File && (onRowDelete ?? OnRowDelete.Keep) != (column.OnRowDelete ?? OnRowDelete.Keep);
            if (!valuesChanged && !onDeleteChanged && !defaultChanged && !requiredChanged && !bucketChanged && !onRowDeleteChanged)
            {
                Error(path, "no_change", $"{name}.{columnName} already looks like this.");
                return operation;
            }

            if (valuesChanged || onDeleteChanged || defaultChanged || requiredChanged)
            {
                Lock(position, table);
            }

            var qualified = Q(name);
            var quotedColumn = SqlText.Quote(columnName);
            if (valuesChanged)
            {
                Statements.Add($"ALTER TABLE {qualified} DROP CONSTRAINT {SqlText.Quote(SqlText.EnumCheckName(name, columnName))}");
            }

            if (onDeleteChanged)
            {
                Statements.Add($"ALTER TABLE {qualified} DROP CONSTRAINT {SqlText.Quote(SqlText.ForeignKeyName(name, columnName))}");
            }

            if (defaultChanged)
            {
                Statements.Add(value is { } literal
                    ? $"ALTER TABLE {qualified} ALTER COLUMN {quotedColumn} SET DEFAULT {DefaultValues.Literal(column.Type, literal)}"
                    : $"ALTER TABLE {qualified} ALTER COLUMN {quotedColumn} DROP DEFAULT");
            }

            if (requiredChanged)
            {
                Statements.Add($"ALTER TABLE {qualified} ALTER COLUMN {quotedColumn} {(required ? "SET" : "DROP")} NOT NULL");
            }

            if (valuesChanged)
            {
                Statements.Add(EnumCheck(name, columnName, values!));
            }

            if (onDeleteChanged)
            {
                Statements.Add(ForeignKey(name, columnName, column.References!, onDelete!.Value));
            }

            table.Columns[table.ColumnIndex(columnName)] = column with
            {
                Required = required,
                Default = value,
                Values = values,
                OnDelete = onDelete,
                Bucket = column.Type == ColumnType.File ? bucket : null,
                OnRowDelete = column.Type == ColumnType.File ? onRowDelete ?? OnRowDelete.Keep : null,
            };
            if (!table.IsNew)
            {
                var target = $"{name}.{columnName}";
                if (requiredChanged && required)
                {
                    Warn(position, MayFail, target, $"Fails if {name} holds a row with no {columnName}.");
                }

                var removed = valuesChanged ? column.Values!.Except(values!, StringComparer.Ordinal).ToList() : [];
                if (removed.Count > 0)
                {
                    Warn(position, Breaking, target, $"Apps that write {string.Join(", ", removed)} to {target} break.");
                    Warn(position, MayFail, target, $"Fails if a row of {name} holds {string.Join(", ", removed)} in {columnName}.");
                }

                if (onDeleteChanged)
                {
                    Warn(position, MayFail, target, $"Rebuilds the foreign key from {target} to {column.References}.");
                }

                if (bucketChanged)
                {
                    Warn(position, Breaking, target,
                        $"Every link of {target} now resolves in the bucket {bucket}; values that name files of the old bucket answer no link.");
                }

                // Spec 0051, AC-2: arming file deletion on a table that already holds rows is data loss to come.
                if (onRowDelete == OnRowDelete.Delete && (onRowDeleteChanged || bucketChanged))
                {
                    Warn(position, Destructive, target,
                        $"Deleting a row of {name} now deletes its {columnName} file from the bucket {bucket}; relation cascades and dropped tables never do.");
                    _confirm.Add((table.Key, target, false));
                }
            }

            return operation with { Default = sentDefault };
        }

        private void DropColumn(int position, string path, string name, string columnName)
        {
            var (table, column) = FindColumn(path, name, columnName);
            if (table is null || column is null)
            {
                return;
            }

            if (column.System)
            {
                Error(path + ".column", "system_column", $"Orvano made {columnName}; it cannot be dropped.");
                return;
            }

            Lock(position, table);
            var gone = table.Indexes.Where(i => i.Columns.Contains(columnName)).ToList();
            table.Indexes.RemoveAll(i => i.Columns.Contains(columnName));
            table.Columns.RemoveAt(table.ColumnIndex(columnName));
            Statements.Add($"ALTER TABLE {Q(name)} DROP COLUMN {SqlText.Quote(columnName)}");
            if (!table.IsNew)
            {
                var target = $"{name}.{columnName}";
                _confirm.Add((table.Key, target, false));
                Warn(position, Destructive, target, gone.Count == 0
                    ? $"Drops {target} and every value in it."
                    : $"Drops {target}, every value in it, and the indexes {string.Join(", ", gone.Select(i => i.Name))}.");
            }
        }

        private MigrationOperation CreateIndex(int position, string path, MigrationOperation operation)
        {
            var name = operation.Table!;
            var table = Find(name);
            if (table is null)
            {
                Error(path + ".table", "table_not_found", $"There is no table {name}.");
                return operation;
            }

            var columns = operation.Columns!;
            var unique = operation.Unique ?? false;
            var failed = false;
            for (var i = 0; i < columns.Count; i++)
            {
                var column = table.Column(columns[i]);
                if (column is null)
                {
                    Error($"{path}.columns[{i}]", "column_not_found", $"The table {name} has no column {columns[i]}.");
                    failed = true;
                }
                else if (column.Type == ColumnType.Json)
                {
                    Error($"{path}.columns[{i}]", "not_indexable", "A json column cannot be in an index.");
                    failed = true;
                }
            }

            if (failed)
            {
                return operation;
            }

            var indexName = SqlText.IndexName(name, columns, unique);
            if (table.Indexes.Any(i => i.Columns.SequenceEqual(columns, StringComparer.Ordinal) && i.Unique == unique))
            {
                Error(path + ".columns", "index_exists", $"{name} already has this index.");
                return operation;
            }

            if (Taken(indexName, except: null))
            {
                Error(path + ".columns", "name_conflict", $"The index name {indexName} already names a table or index.");
                return operation;
            }

            if (table.Indexes.Count >= MaxIndexes)
            {
                Error(path + ".columns", "limit_reached", $"A table holds at most {MaxIndexes} indexes.");
                return operation;
            }

            Lock(position, table);
            var index = new IndexModel(indexName, [.. columns], unique, false);
            table.Indexes.Add(index);
            Statements.Add(CreateIndexSql(name, index));
            if (unique && !table.IsNew)
            {
                Warn(position, MayFail, indexName, $"Fails if {name} holds two rows with the same {string.Join(", ", columns)}.");
            }

            return operation with { Unique = unique };
        }

        private void DropIndex(int position, string path, string name, string indexName)
        {
            var table = Find(name);
            if (table is null)
            {
                Error(path + ".table", "table_not_found", $"There is no table {name}.");
                return;
            }

            var index = table.Indexes.FirstOrDefault(i => i.Name == indexName);
            if (index is null)
            {
                Error(path + ".index", "index_not_found", $"The table {name} has no index {indexName}.");
                return;
            }

            if (index.System)
            {
                Error(path + ".index", "system_index", $"Orvano made {indexName} for {string.Join(", ", index.Columns)}; it goes only with that column.");
                return;
            }

            Lock(position, table);
            table.Indexes.Remove(index);
            Statements.Add($"DROP INDEX {Q(indexName)}");
        }

        private (WorkTable? Table, ColumnModel? Column) FindColumn(string path, string name, string columnName)
        {
            var table = Find(name);
            if (table is null)
            {
                Error(path + ".table", "table_not_found", $"There is no table {name}.");
                return (null, null);
            }

            var column = table.Column(columnName);
            if (column is null)
            {
                Error(path + ".column", "column_not_found", $"The table {name} has no column {columnName}.");
                return (table, null);
            }

            return (table, column);
        }

        private WorkTable? Find(string name) => _tables.FirstOrDefault(t => t.Name == name);

        // Spec 0030, "Flows": merge the sent lists over the table's rules, refuse rules that cannot allow anything or
        // change nothing, warn, then drop and create the four policies and the owner guard.
        private MigrationOperation SetRules(int position, string path, MigrationOperation operation)
        {
            var name = operation.Table!;
            var table = Find(name);
            if (table is null)
            {
                Error(path + ".table", "table_not_found", $"There is no table {name}.");
                return operation;
            }

            var before = table.Rules;
            var change = operation.Rules!;
            var after = PermissionRules.Of(Merge(change.Read, before.Read), Merge(change.Create, before.Create),
                Merge(change.Update, before.Update), Merge(change.Delete, before.Delete));
            if (after.Read.Count == 0)
            {
                foreach (var (action, field) in new[] { (PermissionAction.Update, "update"), (PermissionAction.Delete, "delete") })
                {
                    if (after.For(action).Count > 0)
                    {
                        Error($"{path}.rules.{field}", "needs_read",
                            $"Nobody may read {name}, so a {field} rule could never allow anything. Give read to the same callers.");
                    }
                }

                if (after.Update.Count > 0 || after.Delete.Count > 0)
                {
                    return operation;
                }
            }

            if (Actions.All(a => before.For(a.Action).SequenceEqual(after.For(a.Action))))
            {
                Error(path, "no_change", $"The rules of {name} already look like this.");
                return operation;
            }

            Lock(position, table);
            RuleWarnings(position, table, before, after);
            table.Rules = after;
            Statements.AddRange(RuleCompiler.Statements(Q(name), SqlText.Quote(_target.ApiRole), after));
            return operation with { Rules = TableRulesChange.From(TableRules.From(after)) };
        }

        // Spec 0030, AC-13: exposes when an action gains any or guests; on an existing table, breaking when an action
        // loses a principal (unless it now holds any), and for update and delete when read loses one.
        private void RuleWarnings(int position, WorkTable table, PermissionRules before, PermissionRules after)
        {
            foreach (var (action, verb) in Actions)
            {
                var gained = after.For(action).Except(before.For(action)).ToList();
                if (gained.Any(p => p.Kind == PrincipalKind.Any))
                {
                    Warn(position, Exposes, table.Name, $"Lets anyone, signed out visitors included, {verb} {table.Name}.");
                }
                else if (gained.Any(p => p.Kind == PrincipalKind.Guests))
                {
                    Warn(position, Exposes, table.Name, $"Lets signed out visitors and agents without admin {verb} {table.Name}.");
                }
            }

            if (table.IsNew)
            {
                return;
            }

            var lostRead = LostBy(before, after, PermissionAction.Read);
            foreach (var (action, verb) in Actions)
            {
                var lost = LostBy(before, after, action);
                if (lost.Count > 0)
                {
                    Warn(position, Breaking, table.Name, $"Callers matched by {string.Join(", ", lost)} lose {verb} on {table.Name}.");
                }
                else if (action is PermissionAction.Update or PermissionAction.Delete && lostRead.Count > 0 && after.For(action).Count > 0)
                {
                    Warn(position, Breaking, table.Name,
                        $"Callers matched by {string.Join(", ", lostRead)} lose read on {table.Name}, and with it {verb}, which needs read.");
                }
            }
        }

        private static List<Principal> LostBy(PermissionRules before, PermissionRules after, PermissionAction action) =>
            after.For(action).Any(p => p.Kind == PrincipalKind.Any) ? [] : [.. before.For(action).Except(after.For(action))];

        private static IEnumerable<Principal> Merge(IReadOnlyList<string>? sent, IReadOnlyList<Principal> current) =>
            sent is null ? current : sent.Select(text => Principal.TryParse(text, out var principal, out var error)
                ? principal
                : throw new InvalidOperationException("A principal reached the planner unchecked: " + error));

        /// <summary>Whether a name already names a table, primary key or index in the schema, leaving one table out.</summary>
        private bool Taken(string name, WorkTable? except) =>
            _tables.Where(t => t != except).Any(t => t.RelationNames().Contains(name, StringComparer.Ordinal));

        /// <summary>The once per table <c>locks</c> warning, for a table that existed before this migration.</summary>
        private void Lock(int position, WorkTable table)
        {
            if (!table.IsNew && _locked.Add(table.Key))
            {
                Warn(position, Locks, table.Name, $"Blocks reads and writes on {table.Name} while the migration runs.");
            }
        }

        private static readonly (PermissionAction Action, string Verb)[] Actions =
        [
            (PermissionAction.Read, "read"),
            (PermissionAction.Create, "create"),
            (PermissionAction.Update, "update"),
            (PermissionAction.Delete, "delete"),
        ];

        private void Warn(int position, string kind, string target, string message) => _warnings.Add(new MigrationWarning(position, kind, target, message));

        private void Error(string field, string code, string detail) => Errors.Add(new FieldError("body", field, code, detail));

        private string Q(string name) => SqlText.Quote(_target.Schema) + "." + SqlText.Quote(name);

        private string EnumCheck(string table, string column, IReadOnlyList<string> values) =>
            $"ALTER TABLE {Q(table)} ADD CONSTRAINT {SqlText.Quote(SqlText.EnumCheckName(table, column))} CHECK ({SqlText.Quote(column)} IN ({string.Join(", ", values.Select(SqlText.TextLiteral))}))";

        private string ForeignKey(string table, string column, string references, OnDelete onDelete) =>
            $"ALTER TABLE {Q(table)} ADD CONSTRAINT {SqlText.Quote(SqlText.ForeignKeyName(table, column))} FOREIGN KEY ({SqlText.Quote(column)}) "
            + $"REFERENCES {Q(references)} (\"id\") ON DELETE {ColumnTypes.SqlOnDelete(onDelete)}";

        private string CreateIndexSql(string table, IndexModel index) =>
            $"CREATE {(index.Unique ? "UNIQUE " : "")}INDEX {SqlText.Quote(index.Name)} ON {Q(table)} ({string.Join(", ", index.Columns.Select(SqlText.Quote))})";

        private string UuidFunction() =>
            $"CREATE OR REPLACE FUNCTION {Q("orvano_uuid_v7")}() RETURNS uuid LANGUAGE sql VOLATILE PARALLEL SAFE SET search_path = pg_catalog, pg_temp AS $$ "
            + "SELECT encode(set_bit(set_bit(overlay(uuid_send(gen_random_uuid()) placing substring(int8send((extract(epoch FROM clock_timestamp()) * 1000)::bigint) FROM 3) FROM 1 FOR 6), 52, 1), 53, 1), 'hex')::uuid $$";

        private string UpdatedAtFunction() =>
            $"CREATE OR REPLACE FUNCTION {Q("orvano_set_updated_at")}() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $$ "
            + "BEGIN NEW.updated_at := now(); RETURN NEW; END $$";

        private static IEnumerable<ColumnModel> SystemColumns()
        {
            var now = JsonSerializer.SerializeToElement(DefaultValues.Now);
            yield return new ColumnModel("id", ColumnType.Uuid, true, null, null, null, null, true);
            yield return new ColumnModel("created_at", ColumnType.Datetime, true, now, null, null, null, true);
            yield return new ColumnModel("updated_at", ColumnType.Datetime, true, now, null, null, null, true);
            yield return new ColumnModel("owner_id", ColumnType.Uuid, false, null, null, null, null, true);
        }

        private static bool SameJson(JsonElement? left, JsonElement? right) =>
            (left, right) switch
            {
                (null, null) => true,
                ({ } a, { } b) => JsonElement.DeepEquals(a, b),
                _ => false,
            };
    }
}
