import { KeyRound, Plus } from "lucide-react";
import { Link, usePathname, useSearchParams } from "@/router/navigation";
import { useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";
import { functionSecretsPage, functionsNav, normalisePath } from "@/shell/nav";

import { loaded, useFunctionsQuery } from "./functions";
import { NewFunctionDialog } from "./new-function-dialog";
import { functionHref, secretsHref } from "./routes";
import { EmptyLine } from "@/components/states/empty-line";
import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";

/**
 * The Functions panel of every Functions page (spec 0068, AC-1; the Buckets panel's look): each function by name, the
 * open one marked, Load more past 50, New function for developers and admins, and the Secrets link at the bottom.
 */
export function FunctionPanel({ project }: { project: string }) {
  const functions = useFunctionsQuery(project);
  const current = useSearchParams().get("function");
  const onSecrets = normalisePath(usePathname()) === functionSecretsPage.route;
  const canChange = hasRole(useRole(), "developer");
  const [creating, setCreating] = useState(false);
  const newButton = useRef<HTMLButtonElement>(null);
  const list = loaded(functions.data?.pages);

  return (
    <nav aria-label="Functions" className="flex flex-col gap-1 px-2 py-4">
      <div className="flex h-8 items-center gap-2 px-2">
        <h2 className="flex-1 text-caption font-medium text-ink-muted">
          Functions
        </h2>
        {canChange && (
          <Button
            ref={newButton}
            variant="ghost"
            size="icon-sm"
            aria-label="New function"
            data-palette-opener="functions.new"
            onClick={() => setCreating(true)}
          >
            <Plus aria-hidden="true" />
          </Button>
        )}
      </div>
      {functions.isPending ? (
        <Loading thing="functions" className="px-2" />
      ) : functions.isError ? (
        <LoadError
          compact
          error={functions.error}
          retry={() => void functions.refetch()}
        />
      ) : list.length === 0 ? (
        <EmptyLine className="px-2">No functions yet.</EmptyLine>
      ) : (
        <ul className="flex flex-col gap-0.5">
          {list.map((fn) => {
            const isCurrent = current === fn.name;
            return (
              <li key={fn.id}>
                <Link
                  href={functionHref(
                    functionsNav.deployments.route,
                    project,
                    fn.name,
                  )}
                  aria-current={isCurrent ? "page" : undefined}
                  className={cn(
                    "flex h-8 items-center gap-2 rounded-md px-2 font-mono text-mono outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset",
                    isCurrent
                      ? "bg-brand-subtle text-brand-ink"
                      : "text-ink hover:bg-surface",
                  )}
                >
                  <span className="min-w-0 flex-1 truncate">{fn.name}</span>
                </Link>
              </li>
            );
          })}
        </ul>
      )}
      {functions.hasNextPage && (
        <Button
          variant="ghost"
          size="sm"
          className="justify-start"
          disabled={functions.isFetchingNextPage}
          onClick={() => void functions.fetchNextPage()}
        >
          {functions.isFetchingNextPage ? "Loading more…" : "Load more"}
        </Button>
      )}
      <div className="mt-2 border-t border-border pt-2">
        <Link
          href={secretsHref(project)}
          aria-current={onSecrets ? "page" : undefined}
          className={cn(
            "flex h-8 items-center gap-2 rounded-md px-2 text-body outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset",
            onSecrets
              ? "bg-brand-subtle text-brand-ink"
              : "text-ink hover:bg-surface",
          )}
        >
          <KeyRound aria-hidden="true" className="size-4" />
          Secrets
        </Link>
      </div>
      {canChange && (
        <NewFunctionDialog
          project={project}
          open={creating}
          onOpenChange={setCreating}
          opener={newButton}
        />
      )}
    </nav>
  );
}
