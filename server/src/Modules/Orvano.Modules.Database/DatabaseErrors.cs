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

    public static readonly IReadOnlyList<ErrorDefinition> All =
    [
        MigrationInvalid, MigrationNotFound, MigrationNotPlanned, MigrationExpired, PlanStale, ApplyInProgress,
        ConfirmationRequired, MigrationFailed, TableNotFound, LimitReached,
    ];
}
