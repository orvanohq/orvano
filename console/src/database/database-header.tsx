import { ChevronRight, ChevronsUpDown } from "lucide-react";

import { Button } from "@/components/ui/button";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuRadioGroup,
  DropdownMenuRadioItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import { Link, usePathname, useRouter } from "@/router/navigation";
import { databaseNav, normalisePath } from "@/shell/nav";

import { useDatabases } from "./databases/databases";
import { databaseHref, databasesHref, migrationsHref, sqlHref } from "./routes";

/**
 * The Database area's header (spec 0094, AC-26): the way back to the Databases page and the switcher of the open
 * database. A switch keeps the Migrations page or the SQL console, which every database has; from a table it opens
 * the other database's table list, since the table may not be there.
 */
export function DatabaseHeader({
  project,
  database,
}: {
  project: string;
  database: string;
}) {
  const router = useRouter();
  const path = normalisePath(usePathname());
  const databases = useDatabases(project);
  const names = databases.data?.map((d) => d.name) ?? [];
  // The open one stays in the list while the list loads, fails, or no longer has it.
  const choices = names.includes(database) ? names : [database, ...names];

  const hrefOf = (name: string) =>
    path === databaseNav.migrations.route
      ? migrationsHref(project, name)
      : path === databaseNav.sql.route
        ? sqlHref(project, name)
        : databaseHref(project, name);

  return (
    <nav
      aria-label="Database"
      className="flex min-w-0 flex-wrap items-center gap-1 text-small"
    >
      <Link
        href={databasesHref(project)}
        className="rounded-sm px-1 text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
      >
        Databases
      </Link>
      <ChevronRight aria-hidden="true" className="size-4 text-ink-muted" />
      {/* Not modal: a modal menu hides the page with aria-hidden while its links stay focusable. */}
      <DropdownMenu modal={false}>
        <DropdownMenuTrigger asChild>
          <Button variant="ghost" size="sm" className="max-w-full">
            <span className="text-ink-muted">Database</span>
            <span className="truncate font-mono text-mono text-ink">
              {database}
            </span>
            <ChevronsUpDown aria-hidden="true" className="text-ink-muted" />
          </Button>
        </DropdownMenuTrigger>
        <DropdownMenuContent align="start" className="min-w-56">
          <DropdownMenuLabel>
            {databases.isPending
              ? "Loading databases…"
              : databases.isError
                ? "Could not load the databases"
                : "Switch database"}
          </DropdownMenuLabel>
          <DropdownMenuRadioGroup
            value={database}
            onValueChange={(name) => {
              if (name !== database) {
                router.push(hrefOf(name));
              }
            }}
          >
            {choices.map((name) => (
              <DropdownMenuRadioItem
                key={name}
                value={name}
                className="font-mono text-mono"
              >
                {name}
              </DropdownMenuRadioItem>
            ))}
          </DropdownMenuRadioGroup>
          <DropdownMenuSeparator />
          <DropdownMenuItem
            onSelect={() => router.push(databasesHref(project))}
          >
            All databases
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
    </nav>
  );
}
