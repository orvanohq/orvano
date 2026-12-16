import { useSearchParams } from "@/router/navigation";

/** The database every project has, which can never be renamed or deleted (spec 0094, AC-1). */
export const defaultDatabase = "default";

/** The server's database name rule (spec 0094, AC-2): a lowercase letter, then lowercase letters, digits and `_`, 1 to 32. */
export const databaseNamePattern = /^[a-z][a-z0-9_]{0,31}$/;

/** Names the server keeps for itself (spec 0094, AC-2), so a new database never takes one. */
const reservedNames = new Set([
  "default",
  "databases",
  "backups",
  "restores",
  "tables",
  "migrations",
  "schema",
  "transactions",
  "types",
  "sql",
]);

/** Whether a name is one the server refuses as reserved (AC-2). */
export function isReservedDatabaseName(name: string): boolean {
  return (
    reservedNames.has(name) ||
    name.startsWith("orvano_") ||
    name.startsWith("pg_")
  );
}

/** The database a `?database=` value names: absent or empty means `default` (spec 0094, AC-26). */
export function databaseOf(value: string | null): string {
  return value === null || value === "" ? defaultDatabase : value;
}

/** The open database of the Database area, from the address's `?database=` (spec 0094, AC-26). */
export function useDatabaseName(): string {
  return databaseOf(useSearchParams().get("database"));
}

/** Adds `database` to an address's parameters, only when it is not `default`, so default addresses stay as they were. */
export function withDatabase(
  params: URLSearchParams,
  database: string,
): URLSearchParams {
  if (database !== defaultDatabase) {
    params.set("database", database);
  } else {
    params.delete("database");
  }
  return params;
}
