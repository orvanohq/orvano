import { Plus, SquareFunction } from "lucide-react";
import { Link, useSearchParams } from "@/router/navigation";
import { useEffect, useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { Button } from "@/components/ui/button";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { functionsNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import {
  loaded,
  runtimeName,
  useFunctionsQuery,
  useRuntimes,
} from "./functions";
import { invokeSummary } from "./invoke-rule";
import { NewFunctionDialog } from "./new-function-dialog";
import { functionHref } from "./routes";
import { FunctionStateBadge } from "./state-badge";
import { When } from "@/components/when";

/** The Functions landing (spec 0068, AC-1): every function with its runtime, state, who may call and last change. */
export function FunctionsLanding() {
  const project = useGuardedProjectId();
  const functions = useFunctionsQuery(project);
  const runtimes = useRuntimes(project);
  const canChange = hasRole(useRole(), "developer");
  const list = loaded(functions.data?.pages);
  const deleted = useSearchParams().get("deleted");
  const heading = useRef<HTMLHeadingElement>(null);
  // After a delete the settings page is gone: focus lands here, not on the page body (WCAG 2.4.3, spec 0068 verify).
  useEffect(() => {
    if (deleted) {
      heading.current?.focus();
    }
  }, [deleted]);

  return (
    <div className="flex flex-col gap-4">
      <header className="flex flex-wrap items-end gap-3">
        <div className="flex min-w-0 flex-1 flex-col">
          <h1
            ref={heading}
            tabIndex={-1}
            className="text-h1 font-medium text-ink outline-none"
          >
            Functions
          </h1>
          <p className="text-body text-ink-muted">
            Your project&apos;s server code, built and run in sandboxed
            containers.
          </p>
        </div>
        {canChange && list.length > 0 && (
          <NewFunctionButton project={project} />
        )}
      </header>
      <p role="status" className="text-small text-ink empty:hidden">
        {deleted ? `The function ${deleted} was deleted.` : ""}
      </p>
      {functions.isPending ? (
        <TableSkeleton label="Loading the functions" />
      ) : functions.isError ? (
        <LoadError
          error={functions.error}
          retry={() => void functions.refetch()}
        />
      ) : list.length === 0 ? (
        <EmptyState
          icon={SquareFunction}
          title="No functions yet"
          action={
            canChange ? <NewFunctionButton project={project} /> : undefined
          }
        >
          Create a function, then deploy it by uploading a zip here, with{" "}
          <code className="font-mono text-mono">orvano functions deploy</code>{" "}
          from the CLI, or by linking a GitHub repository.
          {!canChange && " Developers and admins create functions."}
        </EmptyState>
      ) : (
        <>
          <TableScroll label="Functions">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Function</TableHead>
                  <TableHead>Runtime</TableHead>
                  <TableHead>State</TableHead>
                  <TableHead>Who may call</TableHead>
                  <TableHead>Updated</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {list.map((fn) => (
                  <TableRow key={fn.id}>
                    <TableCell>
                      <Link
                        href={functionHref(
                          functionsNav.deployments.route,
                          project,
                          fn.name,
                        )}
                        className="rounded-sm font-mono text-mono text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
                      >
                        {fn.name}
                      </Link>
                    </TableCell>
                    <TableCell className="text-ink">
                      {runtimeName(runtimes.data?.items, fn.runtime)}
                    </TableCell>
                    <TableCell>
                      <FunctionStateBadge fn={fn} />
                    </TableCell>
                    <TableCell className="text-ink">
                      {invokeSummary(fn.invoke)}
                    </TableCell>
                    <TableCell className="text-ink">
                      <When value={fn.updated_at} />
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {functions.hasNextPage && (
            <Button
              variant="secondary"
              className="self-start"
              disabled={functions.isFetchingNextPage}
              onClick={() => void functions.fetchNextPage()}
            >
              {functions.isFetchingNextPage ? "Loading more…" : "Load more"}
            </Button>
          )}
        </>
      )}
    </div>
  );
}

function NewFunctionButton({ project }: { project: string }) {
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  return (
    <>
      <Button ref={button} onClick={() => setOpen(true)}>
        <Plus aria-hidden="true" data-icon="inline-start" />
        New function
      </Button>
      <NewFunctionDialog
        project={project}
        open={open}
        onOpenChange={setOpen}
        opener={button}
      />
    </>
  );
}
