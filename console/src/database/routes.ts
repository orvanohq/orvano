import { databaseNav, serviceNav } from "@/shell/nav";

import { withDatabase } from "./database-name";

/** The address of a Database page in one database: the route with `?project=`, `?database=` (unless `default`), then more. */
function databaseAddress(
  route: string,
  project: string,
  database: string,
  extra: Record<string, string> = {},
) {
  const params = withDatabase(new URLSearchParams({ project }), database);
  for (const [name, value] of Object.entries(extra)) {
    params.set(name, value);
  }
  return `${route}?${params.toString()}`;
}

/** The Databases page's address (spec 0094, AC-26). */
export function databasesHref(project: string) {
  return `${serviceNav.database.route}?${new URLSearchParams({ project }).toString()}`;
}

/** One database's landing, its table list (spec 0094, AC-26). */
export function databaseHref(project: string, database: string) {
  return databaseAddress(databaseNav.rows.route, project, database);
}

/** A table page's address (spec 0034, *Routes and helpers*): the route with `?project=`, `?database=` and `?table=`. */
export function tableHref(
  route: string,
  project: string,
  database: string,
  table: string,
) {
  return databaseAddress(route, project, database, { table });
}

/** The Migrations page's address, with an optional status filter and an open migration. */
export function migrationsHref(
  project: string,
  database: string,
  options: { status?: string; migration?: string } = {},
) {
  const extra: Record<string, string> = {};
  if (options.status) {
    extra.status = options.status;
  }
  if (options.migration) {
    extra.migration = options.migration;
  }
  return databaseAddress(
    databaseNav.migrations.route,
    project,
    database,
    extra,
  );
}

/** The SQL console's address (spec 0039, AC-20). */
export function sqlHref(project: string, database: string) {
  return databaseAddress(databaseNav.sql.route, project, database);
}

/** The Backups page's address (spec 0092, AC-21): project wide, so it takes no database. */
export function backupsHref(project: string) {
  return `${databaseNav.backups.route}?${new URLSearchParams({ project }).toString()}`;
}
