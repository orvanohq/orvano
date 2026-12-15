import { databaseNav } from "@/shell/nav";

/** A table page's address (spec 0034, *Routes and helpers*): the route with `?project=` and `?table=`. */
export function tableHref(route: string, project: string, table: string) {
  return `${route}?${new URLSearchParams({ project, table }).toString()}`;
}

/** The Migrations page's address, with an optional status filter and an open migration. */
export function migrationsHref(
  project: string,
  options: { status?: string; migration?: string } = {},
) {
  const params = new URLSearchParams({ project });
  if (options.status) {
    params.set("status", options.status);
  }
  if (options.migration) {
    params.set("migration", options.migration);
  }
  return `${databaseNav.migrations.route}?${params.toString()}`;
}

/** The SQL console's address (spec 0039, AC-20). */
export function sqlHref(project: string) {
  return `${databaseNav.sql.route}?${new URLSearchParams({ project }).toString()}`;
}

/** The Backups page's address (spec 0092, AC-21). */
export function backupsHref(project: string) {
  return `${databaseNav.backups.route}?${new URLSearchParams({ project }).toString()}`;
}
