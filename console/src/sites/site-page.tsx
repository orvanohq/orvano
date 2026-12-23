import { ReadOnlyNote } from "@/components/read-only-note";
import { useQueryClient } from "@tanstack/react-query";
import { History, SearchX } from "lucide-react";
import { OrvanoApiError } from "orvano";
import { useEffect, useRef, useState, type ReactNode } from "react";

import type { Site } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { CopyButton } from "@/components/copy-button";
import { SectionNav } from "@/components/section-nav";
import { EmptyState } from "@/components/states/empty-state";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { Button } from "@/components/ui/button";
import { ProblemAlert } from "@/functions/problem-alert";
import { isStale } from "@/functions/problems";
import { defaultFilters, filtersQuery } from "@/logs/filters";
import { ConfirmDialog } from "@/members/confirm-dialog";
import {
  Link,
  usePathname,
  useRouter,
  useSearchParams,
} from "@/router/navigation";
import { normalisePath, serviceNav, siteTabs } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { ShortId, StatusLine, TenantLink } from "./parts";
import { siteHref, sitesHref } from "./routes";
import {
  frameworkText,
  rollbackSite,
  shortId,
  siteKey,
  sitesKey,
  useSite,
  useSiteSaved,
} from "./sites";

/** What a site tab gets: the project, the site and whether the person may change it. */
export type SiteTabProps = {
  project: string;
  site: Site;
  canChange: boolean;
};

/** The id of a site page's heading, which takes focus when a dialog or sheet has nothing better to return it to. */
export const siteHeadingId = "site-heading";

/** Moves focus to the site heading. */
export function focusSiteHeading() {
  document.getElementById(siteHeadingId)?.focus();
}

/**
 * One site's page (spec 0090, AC-3): "Sites" over the name, the framework, the production address and deployment,
 * Roll back, the tab strip and the tab. No `site` replaces the address with the list; an unknown one shows "Site not
 * found".
 */
export function SitePage({
  readOnlyNote,
  children,
}: {
  readOnlyNote?: string;
  children: (props: SiteTabProps) => ReactNode;
}) {
  const project = useGuardedProjectId();
  const name = useSearchParams().get("site");
  const router = useRouter();
  const canChange = hasRole(useRole(), "developer");
  const site = useSite(project, name ?? "");

  useEffect(() => {
    if (!name) {
      router.replace(sitesHref(project));
    }
  }, [name, project, router]);

  if (!name) {
    return null;
  }
  if (site.isPending) {
    return (
      <div className="flex flex-col gap-4">
        <Heading name={name} />
        <TableSkeleton label="Loading the site" />
      </div>
    );
  }
  if (site.isError) {
    if (
      site.error instanceof OrvanoApiError &&
      site.error.code === "site.not_found"
    ) {
      return <SiteNotFound project={project} name={name} />;
    }
    return (
      <div className="flex flex-col gap-4">
        <Heading name={name} />
        <LoadError error={site.error} retry={() => void site.refetch()} />
      </div>
    );
  }

  const info = site.data;
  return (
    <div className="flex flex-col gap-4">
      <SiteHeader project={project} site={info} canChange={canChange} />
      <SiteTabs project={project} name={info.name} />
      {!canChange && readOnlyNote && <ReadOnlyNote text={readOnlyNote} />}
      {children({ project, site: info, canChange })}
    </div>
  );
}

function SiteHeader({ project, site, canChange }: SiteTabProps) {
  const client = useQueryClient();
  const saved = useSiteSaved(project, site.name);
  const [rolling, setRolling] = useState(false);
  const [status, setStatus] = useState("");
  const [error, setError] = useState<unknown>(null);
  const rollButton = useRef<HTMLButtonElement>(null);
  const previous = site.previous_production_deployment_id;

  const rollBack = async () => {
    setError(null);
    setStatus("");
    try {
      const next = await rollbackSite(project, site.name);
      saved(next);
      setStatus(
        next.production_deployment_id
          ? `Rolled back. ${shortId(next.production_deployment_id)} is on production.`
          : "Rolled back.",
      );
    } catch (failure) {
      setError(failure);
      if (!isStale(failure)) {
        return;
      }
    }
    await Promise.all([
      client.invalidateQueries({ queryKey: siteKey(project, site.name) }),
      client.invalidateQueries({ queryKey: sitesKey(project) }),
    ]);
  };

  return (
    <header className="flex flex-col gap-2">
      <div className="flex flex-wrap items-end gap-3">
        <Heading name={site.name} />
        <div className="ml-auto flex flex-wrap items-center gap-3">
          {site.framework === "nextjs" && (
            <Link
              href={`${serviceNav.logs.route}?${filtersQuery(project, {
                ...defaultFilters,
                service: "sites",
              })}`}
              className="text-small text-brand-ink underline underline-offset-2"
            >
              Open in Logs
            </Link>
          )}
          {canChange && previous && (
            <Button
              ref={rollButton}
              variant="secondary"
              onClick={() => setRolling(true)}
            >
              <History aria-hidden="true" data-icon="inline-start" />
              Roll back
            </Button>
          )}
        </div>
      </div>
      <dl className="flex flex-wrap items-center gap-x-6 gap-y-1 text-small">
        <div className="flex items-center gap-1.5">
          <dt className="text-ink-muted">Framework</dt>
          <dd className="text-ink">{frameworkText(site.framework)}</dd>
        </div>
        <div className="flex min-w-0 items-center gap-1.5">
          <dt className="text-ink-muted">Production</dt>
          <dd className="flex min-w-0 items-center gap-1">
            {site.url ? (
              <>
                <TenantLink url={site.url} />
                <CopyButton
                  value={site.url}
                  label="Copy the production address"
                />
              </>
            ) : (
              <span className="text-ink-muted">No production deployment</span>
            )}
          </dd>
        </div>
        {site.production_deployment_id && (
          <div className="flex items-center gap-1.5">
            <dt className="text-ink-muted">Deployment</dt>
            <dd>
              <ShortId id={site.production_deployment_id} />
            </dd>
          </div>
        )}
      </dl>
      <StatusLine text={status} />
      <ProblemAlert error={error} />
      {previous && (
        <ConfirmDialog
          open={rolling}
          onOpenChange={setRolling}
          title="Roll back production?"
          description={`Production goes back to deployment ${shortId(previous)}${site.url ? `, and visitors to ${site.url} see it at once` : ""}. You can roll back again to undo it.`}
          action="Roll back"
          onConfirm={rollBack}
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            if (rollButton.current?.isConnected) {
              rollButton.current.focus();
            } else {
              focusSiteHeading();
            }
          }}
        />
      )}
    </header>
  );
}

/** A site the project does not have (AC-3). */
function SiteNotFound({ project, name }: { project: string; name: string }) {
  return (
    <div className="flex flex-col gap-6">
      <Heading name={name} />
      <EmptyState
        icon={SearchX}
        title="Site not found"
        action={
          <Button variant="secondary" asChild>
            <Link href={sitesHref(project)}>See all sites</Link>
          </Button>
        }
      >
        This project has no site named {name}. It may have been deleted.
      </EmptyState>
    </div>
  );
}

function Heading({ name }: { name: string }) {
  return (
    <div className="flex min-w-0 flex-col">
      <p className="text-caption font-medium text-ink-muted">Sites</p>
      <h1
        id={siteHeadingId}
        tabIndex={-1}
        className="truncate font-mono text-h1 font-medium text-ink outline-none"
      >
        {name}
      </h1>
    </div>
  );
}

/** The site's tab strip (AC-3): `SectionNav` over `siteTabs`. */
function SiteTabs({ project, name }: { project: string; name: string }) {
  const path = normalisePath(usePathname());
  return (
    <SectionNav
      label="Site pages"
      items={siteTabs.map((tab) => ({
        href: siteHref(tab.route, project, name),
        label: tab.label,
        current: tab.route === path ? "page" : false,
      }))}
    />
  );
}
