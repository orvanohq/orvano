using Orvano.Wire.Errors;

namespace Orvano.Modules.Database;

/// <summary>The Database module's error codes (spec 0028, "Error codes").</summary>
internal static class DatabaseErrors
{
    private const string Docs = "/docs/database/tables-and-migrations/";

    public static readonly ErrorDefinition MigrationInvalid = new("db.migration_invalid", 422, "The operations do not fit the schema",
        "The operations are well formed, but at least one does not fit the project's current schema. errors lists each, with the operation and field.",
        "Fix each listed operation, or read the schema with GET /v1/db/{database}/schema first, then plan again.",
        Docs);

    public static readonly ErrorDefinition MigrationNotFound = new("db.migration_not_found", 404, "No such migration",
        "This project has no migration with that ID. It may have been discarded, or trimmed after it expired.",
        "List the database's migrations with GET /v1/db/{database}/migrations.",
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

    public static readonly ErrorDefinition ConfirmationRequired = new("db.confirmation_required", 422, "Confirm what this change drops",
        "The change drops data for good. To apply a migration that drops a table or column, confirm must list exactly the names in the plan's confirm, in any order; to delete a database, confirm must repeat its name.",
        "Send confirm with the plan's confirm list, or with the database's name.",
        Docs);

    public static readonly ErrorDefinition MigrationFailed = new("db.migration_failed", 422, "A statement failed, so nothing changed",
        "Postgres refused one of the migration's statements, for example a unique index over duplicate values or a required column holding nulls. The whole migration rolled back. errors holds one entry: field sql[n] names the statement, code is the Postgres SQLSTATE.",
        "Fix the data the message names, then apply the same plan again, or discard it.",
        Docs);

    public static readonly ErrorDefinition TableNotFound = new("db.table_not_found", 404, "No such table",
        "This project has no table with that name.",
        "List the database's tables with GET /v1/db/{database}/schema.",
        Docs);

    public static readonly ErrorDefinition LimitReached = new("db.limit_reached", 409, "A database limit was reached",
        "A database holds at most 100 open plans (planned, not expired and not stale), and a project at most Database:Databases:MaxPerProject databases (20 by default), default included.",
        "Apply or discard a plan, then plan again; or delete a database you no longer need before creating another.",
        Docs);

    // The databases of a project (spec 0094, "Error codes").
    private const string DatabasesDocs = "/docs/database/databases/";

    public static readonly ErrorDefinition DatabaseNotFound = new("db.database_not_found", 404, "No such database",
        "This project has no database with that name. Every project has default; other databases exist only after they are created, and a deleted one is gone.",
        "List the project's databases with GET /v1/db/databases, or create this one first.",
        DatabasesDocs);

    public static readonly ErrorDefinition DatabaseExists = new("db.database_exists", 409, "The name is taken",
        "This project already has a database with that name, or the name is default, which every project has.",
        "Pick another name, or use the existing database.",
        DatabasesDocs);

    public static readonly ErrorDefinition DatabaseBusy = new("db.database_busy", 409, "The database is in use",
        "A row transaction or another change held one of the database's tables longer than Database:Databases:DeleteLockTimeout, so the delete stopped and nothing changed.",
        "Retry in a moment, when the database is quieter.",
        DatabasesDocs);

    public static readonly ErrorDefinition DatabaseProtected = new("db.database_protected", 409, "The default database cannot be deleted",
        "Every project keeps its default database for as long as the project exists.",
        "Delete its tables with a migration instead, or delete the whole project.",
        DatabasesDocs);

    // The Rows API's codes (spec 0032, "Error codes").
    private const string RowDocs = "/docs/database/rows/";

    public static readonly ErrorDefinition RowNotFound = new("db.row_not_found", 404, "No such row",
        "The table has no row with that ID, or the table's rules do not let you read it. The two answer alike, so a hidden row stays hidden.",
        "Check the ID, or list the rows you can read with GET /v1/db/{database}/{table}.",
        RowDocs);

    public static readonly ErrorDefinition ColumnNotFound = new("db.column_not_found", 400, "No such column",
        "filter, sort or select names a column the table does not have. errors lists each one; the hint names the closest column.",
        "Fix the column names, or read the table's columns with GET /v1/db/{database}/tables/{table}.",
        RowDocs);

    public static readonly ErrorDefinition PermissionDenied = new("db.permission_denied", 403, "The table's rules do not allow this",
        "The table's permission rules do not let you make this change, for example an update of a row you may read but not change.",
        "Sign in as a user the rules allow, or change the table's rules with a set_rules migration.",
        RowDocs);

    public static readonly ErrorDefinition RelationNotFound = new("db.relation_not_found", 422, "The related row does not exist",
        "A relation column names a row that does not exist in its target table, or that you may not read. errors names each field.",
        "Send the ID of a row of the target table that you can read.",
        RowDocs);

    public static readonly ErrorDefinition FileNotFound = new("db.file_not_found", 422, "The file does not exist",
        "A file column names a file that does not exist in the column's bucket, or that you may not read. errors names each field.",
        "Upload the file to the column's bucket first, or send a file ID you may read. A column made before spec 0051 has no bucket: set one with alter_column.",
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

    // The SQL console's codes (spec 0039, "API surface").
    private const string SqlDocs = "/docs/database/sql-console/";

    public static readonly ErrorDefinition SqlNotAQuery = new("db.sql_not_a_query", 422, "Only one query can run here",
        "The SQL console runs one query that starts with SELECT, WITH, VALUES or TABLE. The text holds no query, starts with another statement, or holds a semicolon (inside a string too: use chr(59) for a semicolon in a value).",
        "Run one query that starts with SELECT, WITH, VALUES or TABLE, without a semicolon inside it. Change data in the table editor or through a migration.",
        SqlDocs);

    public static readonly ErrorDefinition SqlReadOnly = new("db.sql_read_only", 422, "Writes are not allowed",
        "Postgres refused the query because it tried to write in the console's read only transaction (SQLSTATE 25006). Nothing changed. errors holds one entry whose code is the SQLSTATE.",
        "The SQL console only reads. Change data in the table editor or through a migration.",
        SqlDocs);

    public static readonly ErrorDefinition SqlTimeout = new("db.sql_timeout", 422, "The query took too long",
        "The query ran past the console's statement timeout (10 seconds by default) or waited on a lock past 3 seconds, and Postgres stopped it. errors holds one entry whose code is the SQLSTATE.",
        "Add a filter or a LIMIT, or ask for fewer rows. A query that waits on a lock may be behind a running migration.",
        SqlDocs);

    public static readonly ErrorDefinition SqlFailed = new("db.sql_failed", 422, "The query failed",
        "Postgres refused the query, for example a syntax error, an unknown table or column, or a right the console's login does not hold. detail is the SQLSTATE, Postgres's message and the position in your text; errors holds one entry whose code is the SQLSTATE.",
        "Check the query and run it again.",
        SqlDocs);

    public static readonly ErrorDefinition SqlBusy = new("db.sql_busy", 429, "Too many queries are running",
        "Orvano runs at most a few console queries at once, and at most 2 for one project. This one did not start.",
        "Wait a moment and run the query again.",
        SqlDocs);

    public static readonly ErrorDefinition SqlUnavailable = new("db.sql_unavailable", 503, "The console cannot reach the database",
        "Orvano could not open a connection as the project's SQL login: Postgres is starting or shutting down, refused the connection, the login is missing, or it could still take locks every project shares, which a Postgres administrator has to change on a database whose owner is no superuser.",
        "Try again shortly. If it keeps failing, restart Orvano so it can repair the project's SQL login, and see the docs for the statement an administrator runs.",
        SqlDocs);

    public static readonly IReadOnlyList<ErrorDefinition> All =
    [
        MigrationInvalid, MigrationNotFound, MigrationNotPlanned, MigrationExpired, PlanStale, ApplyInProgress,
        ConfirmationRequired, MigrationFailed, TableNotFound, LimitReached,
        DatabaseNotFound, DatabaseExists, DatabaseBusy, DatabaseProtected,
        RowNotFound, ColumnNotFound, PermissionDenied, RelationNotFound, FileNotFound, UniqueViolation, RowReferenced, RowLocked, QueryTimeout, SchemaChanged,
        ConditionFailed,
        SqlNotAQuery, SqlReadOnly, SqlTimeout, SqlFailed, SqlBusy, SqlUnavailable,
    ];
}
