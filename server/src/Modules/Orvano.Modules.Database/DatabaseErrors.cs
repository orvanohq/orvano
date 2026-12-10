using Orvano.Wire.Errors;

namespace Orvano.Modules.Database;

/// <summary>The Database module's error codes (spec 0028, "Error codes").</summary>
internal static class DatabaseErrors
{
    private const string Docs = "/docs/database/tables-and-migrations/";

    public static readonly ErrorDefinition MigrationInvalid = new("db.migration_invalid", 422, "The operations do not fit the schema",
        "The operations are well formed, but at least one does not fit the project's current schema. errors lists each, with the operation and field.",
        "Fix each listed operation, or read the schema with GET /v1/db/schema first, then plan again.",
        Docs);

    public static readonly ErrorDefinition MigrationNotFound = new("db.migration_not_found", 404, "No such migration",
        "This project has no migration with that ID. It may have been discarded, or trimmed after it expired.",
        "List the project's migrations with GET /v1/db/migrations.",
        Docs);

    public static readonly ErrorDefinition MigrationNotPlanned = new("db.migration_not_planned", 409, "The migration was already applied",
        "An applied migration is final: it cannot be applied again or discarded.",
        "Plan a new migration for any further change.",
        Docs);

    public static readonly ErrorDefinition MigrationExpired = new("db.migration_expired", 409, "The plan expired",
        "A plan can be applied only until its expires_at.",
        "Plan the same operations again, then apply the new plan.",
        Docs);

    public static readonly ErrorDefinition PlanStale = new("db.plan_stale", 409, "The schema changed since this plan",
        "Another migration was applied after this one was planned, or Orvano would now write different SQL for it, so what you reviewed is not what would run.",
        "Plan the same operations again, review the new plan, then apply it.",
        Docs);

    public static readonly ErrorDefinition ApplyInProgress = new("db.apply_in_progress", 409, "Another change holds the schema",
        "Another migration is being applied, or the project is being deleted, so this apply could not take the schema lock in time.",
        "Wait for the Retry-After seconds, then apply again.",
        Docs);

    public static readonly ErrorDefinition ConfirmationRequired = new("db.confirmation_required", 422, "Confirm what this migration drops",
        "The migration drops a table or column. confirm must list exactly the names in the plan's confirm, in any order.",
        "Send confirm with the plan's confirm list.",
        Docs);

    public static readonly ErrorDefinition MigrationFailed = new("db.migration_failed", 422, "A statement failed, so nothing changed",
        "Postgres refused one of the migration's statements, for example a unique index over duplicate values or a required column holding nulls. The whole migration rolled back. errors holds one entry: field sql[n] names the statement, code is the Postgres SQLSTATE.",
        "Fix the data the message names, then apply the same plan again, or discard it.",
        Docs);

    public static readonly ErrorDefinition TableNotFound = new("db.table_not_found", 404, "No such table",
        "This project has no table with that name.",
        "List the project's tables with GET /v1/db/schema.",
        Docs);

    public static readonly ErrorDefinition LimitReached = new("db.limit_reached", 409, "Too many open plans",
        "A project holds at most 100 open plans (planned, not expired and not stale).",
        "Apply or discard a plan, then plan again.",
        Docs);

    // The Rows API's codes (spec 0032, "Error codes").
    private const string RowDocs = "/docs/database/rows/";

    public static readonly ErrorDefinition RowNotFound = new("db.row_not_found", 404, "No such row",
        "The table has no row with that ID, or the table's rules do not let you read it. The two answer alike, so a hidden row stays hidden.",
        "Check the ID, or list the rows you can read with GET /v1/db/{table}.",
        RowDocs);

    public static readonly ErrorDefinition ColumnNotFound = new("db.column_not_found", 400, "No such column",
        "filter, sort or select names a column the table does not have. errors lists each one; the hint names the closest column.",
        "Fix the column names, or read the table's columns with GET /v1/db/tables/{table}.",
        RowDocs);

    public static readonly ErrorDefinition PermissionDenied = new("db.permission_denied", 403, "The table's rules do not allow this",
        "The table's permission rules do not let you make this change, for example an update of a row you may read but not change.",
        "Sign in as a user the rules allow, or change the table's rules with a set_rules migration.",
        RowDocs);

    public static readonly ErrorDefinition RelationNotFound = new("db.relation_not_found", 422, "The related row does not exist",
        "A relation column names a row that does not exist in its target table, or that you may not read. errors names each field.",
        "Send the ID of a row of the target table that you can read.",
        RowDocs);

    public static readonly ErrorDefinition UniqueViolation = new("db.unique_violation", 409, "A row already holds this value",
        "A unique index of the table already holds the value. The detail names the index's columns, never the value.",
        "Send another value, or update the row that holds it.",
        RowDocs);

    public static readonly ErrorDefinition RowReferenced = new("db.row_referenced", 409, "Other rows still point at this row",
        "A relation with on_delete restrict still points at the row. The detail names the referencing table and column, never a row.",
        "Delete or change the rows that point at it first, or change the relation's on_delete.",
        RowDocs);

    public static readonly ErrorDefinition RowLocked = new("db.row_locked", 409, "Another request holds the row",
        "Another change held the row or table too long, or two changes deadlocked, so this one stopped and changed nothing.",
        "Retry the request.",
        RowDocs);

    public static readonly ErrorDefinition QueryTimeout = new("db.query_timeout", 503, "The query took too long",
        "The statement passed its time limit (15 seconds under rules, 60 with bypass) and was stopped. contains and an unfiltered count read every row.",
        "Narrow the filter, page with a smaller limit, or add an index on the filtered or sorted columns.",
        RowDocs);

    public static readonly ErrorDefinition SchemaChanged = new("db.schema_changed", 409, "The table changed during the request",
        "A migration changed the table between reading its schema and running the statement, so nothing changed.",
        "Retry the request; it reads the new schema.",
        RowDocs);

    // The server transactions code (spec 0038, "Error codes").
    public static readonly ErrorDefinition ConditionFailed = new("db.condition_failed", 409, "The row no longer matches the filter",
        "A transaction step's filter did not match the row when the step locked it: another change got there first, so the whole transaction rolled back. The row exists and you may change it.",
        "Read the row again, then send the transaction with the values you read in filter.",
        "/docs/database/transactions/");

    public static readonly IReadOnlyList<ErrorDefinition> All =
    [
        MigrationInvalid, MigrationNotFound, MigrationNotPlanned, MigrationExpired, PlanStale, ApplyInProgress,
        ConfirmationRequired, MigrationFailed, TableNotFound, LimitReached,
        RowNotFound, ColumnNotFound, PermissionDenied, RelationNotFound, UniqueViolation, RowReferenced, RowLocked, QueryTimeout, SchemaChanged,
        ConditionFailed,
    ];
}
