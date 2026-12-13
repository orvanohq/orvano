"use client";

import { SearchX } from "lucide-react";
import Link from "next/link";
import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { useEffect, type ReactNode } from "react";
import { OrvanoApiError } from "orvano";

import type { FunctionInfo } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { CopyButton } from "@/components/copy-button";
import { EmptyState } from "@/components/empty-state";
import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";
import { LoadFailed, MembersLoading } from "@/members/members-table";
import { functionTabs, normalisePath } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import {
  functionState,
  functionUrl,
  isBuilding,
  runtimeName,
  useFunction,
  useRuntimes,
} from "./functions";
import { functionHref, functionsHref } from "./routes";
import { FunctionStateBadge } from "./state-badge";

/** What a function tab gets: the project, the function and whether the person may change it. */
export type FunctionTabProps = {
  project: string;
  fn: FunctionInfo;
  canChange: boolean;
};

/** The id of a function page's heading, which takes focus when a dialog or sheet has nothing better to return it to. */
export const functionHeadingId = "function-heading";

/** Moves focus to the function heading. */
export function focusFunctionHeading() {
  document.getElementById(functionHeadingId)?.focus();
}

/**
 * One function's page (spec 0068, AC-3): "Functions" over the name, the runtime, the state and the HTTP address, the
 * tab strip and the tab. No `function` replaces the address with the list; an unknown one shows "Function not found".
 */
export function FunctionPage({
  readOnlyNote,
  children,
}: {
  readOnlyNote?: string;
  children: (props: FunctionTabProps) => ReactNode;
}) {
  const project = useGuardedProjectId();
  const name = useSearchParams().get("function");
  const router = useRouter();
  const canChange = hasRole(useRole(), "developer");
  const fn = useFunction(project, name ?? "");
  const runtimes = useRuntimes(project);

  useEffect(() => {
    if (!name) {
      router.replace(functionsHref(project));
    }
  }, [name, project, router]);

  if (!name) {
    return null;
  }
  if (fn.isPending) {
    return <MembersLoading label="Loading the function" />;
  }
  if (fn.isError) {
    if (
      fn.error instanceof OrvanoApiError &&
      fn.error.code === "function.not_found"
    ) {
      return <FunctionNotFound project={project} name={name} />;
    }
    return <LoadFailed error={fn.error} retry={() => void fn.refetch()} />;
  }

  const info = fn.data;
  const url = functionUrl(project, info.name);
  return (
    <div className="flex flex-col gap-4">
      <header className="flex flex-col gap-2">
        <Heading name={info.name} />
        <dl className="flex flex-wrap items-center gap-x-6 gap-y-1 text-small">
          <div className="flex items-center gap-1.5">
            <dt className="text-ink-muted">State</dt>
            <dd className="flex items-center gap-2">
              <FunctionStateBadge fn={info} />
              {functionState(info) === "live" && isBuilding(info) && (
                <span className="rounded-sm border border-border px-1.5 text-caption text-ink">
                  Building
                </span>
              )}
            </dd>
          </div>
          <div className="flex items-center gap-1.5">
            <dt className="text-ink-muted">Runtime</dt>
            <dd className="text-ink">
              {runtimeName(runtimes.data?.items, info.runtime)}
            </dd>
          </div>
          <div className="flex min-w-0 items-center gap-1.5">
            <dt className="text-ink-muted">Address</dt>
            <dd className="flex min-w-0 items-center gap-1">
              <code className="truncate font-mono text-mono-small text-ink">
                {url}
              </code>
              <CopyButton value={url} label="Copy the function's address" />
            </dd>
          </div>
        </dl>
      </header>
      <FunctionTabs project={project} name={info.name} />
      {!canChange && readOnlyNote && <ReadOnlyNote text={readOnlyNote} />}
      {children({ project, fn: info, canChange })}
    </div>
  );
}

/** A function the project does not have (AC-3). */
function FunctionNotFound({
  project,
  name,
}: {
  project: string;
  name: string;
}) {
  return (
    <div className="flex flex-col gap-6">
      <Heading name={name} />
      <EmptyState
        icon={SearchX}
        title="Function not found"
        action={
          <Button variant="secondary" asChild>
            <Link href={functionsHref(project)}>See all functions</Link>
          </Button>
        }
      >
        This project has no function named {name}. It may have been deleted.
      </EmptyState>
    </div>
  );
}

function Heading({ name }: { name: string }) {
  return (
    <div className="flex min-w-0 flex-col">
      <p className="text-caption font-medium text-ink-muted">Functions</p>
      <h1
        id={functionHeadingId}
        tabIndex={-1}
        className="truncate font-mono text-h1 font-medium text-ink outline-none"
      >
        {name}
      </h1>
    </div>
  );
}

/** The viewer's note (AC-19). */
export function ReadOnlyNote({ text }: { text: string }) {
  return (
    <p className="rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink">
      {text}
    </p>
  );
}

/** The tab strip: links with `aria-current`, the current one underlined, never colour alone (AC-20). */
function FunctionTabs({ project, name }: { project: string; name: string }) {
  const path = normalisePath(usePathname());
  return (
    <nav
      aria-label="Function pages"
      className="overflow-x-auto border-b border-border"
    >
      <ul className="-mb-px flex gap-4">
        {functionTabs.map((tab) => {
          const current = tab.route === path;
          return (
            <li key={tab.route}>
              <Link
                href={functionHref(tab.route, project, name)}
                aria-current={current ? "page" : undefined}
                className={cn(
                  "inline-flex h-9 items-center border-b-2 px-1 text-body font-medium whitespace-nowrap outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2",
                  current
                    ? "border-brand text-ink"
                    : "border-transparent text-ink-muted hover:text-ink",
                )}
              >
                {tab.label}
              </Link>
            </li>
          );
        })}
      </ul>
    </nav>
  );
}
