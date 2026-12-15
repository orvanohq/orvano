import { Globe, Plus } from "lucide-react";
import { useEffect, useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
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
import { When } from "@/components/when";
import { Link, useSearchParams } from "@/router/navigation";
import { sitesNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { NewSiteDialog } from "./new-site-dialog";
import { StatusLine, TenantLink } from "./parts";
import { siteHref } from "./routes";
import { frameworkText, loaded, useSitesQuery } from "./sites";

/** The Sites landing (spec 0090, AC-1): every site with its framework, production address and last change. */
export function SitesLanding() {
  const project = useGuardedProjectId();
  const sites = useSitesQuery(project);
  const canChange = hasRole(useRole(), "developer");
  const list = loaded(sites.data?.pages);
  const deleted = useSearchParams().get("deleted");
  const heading = useRef<HTMLHeadingElement>(null);
  // After a delete the settings page is gone: focus lands here, not on the page body (WCAG 2.4.3).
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
            Sites
          </h1>
          <p className="text-body text-ink-muted">
            Your project&apos;s front ends: static files or Next.js apps, each
            on its own address.
          </p>
        </div>
        {canChange && list.length > 0 && <NewSiteButton project={project} />}
      </header>
      <StatusLine text={deleted ? `The site ${deleted} was deleted.` : ""} />
      {sites.isPending ? (
        <TableSkeleton label="Loading the sites" />
      ) : sites.isError ? (
        <LoadError error={sites.error} retry={() => void sites.refetch()} />
      ) : list.length === 0 ? (
        <EmptyState
          icon={Globe}
          title="No sites yet"
          action={canChange ? <NewSiteButton project={project} /> : undefined}
        >
          Create a site, then deploy it by uploading a zip here, with{" "}
          <code className="font-mono text-mono">orvano sites deploy</code> from
          the CLI, or by linking a GitHub repository.
          {!canChange && " Developers and admins create sites."}
        </EmptyState>
      ) : (
        <>
          <TableScroll label="Sites">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Site</TableHead>
                  <TableHead>Framework</TableHead>
                  <TableHead>Production address</TableHead>
                  <TableHead>Updated</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {list.map((site) => (
                  <TableRow key={site.id}>
                    <TableCell>
                      <Link
                        href={siteHref(
                          sitesNav.deployments.route,
                          project,
                          site.name,
                        )}
                        className="rounded-sm font-mono text-mono text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
                      >
                        {site.name}
                      </Link>
                    </TableCell>
                    <TableCell className="text-ink">
                      {frameworkText(site.framework)}
                    </TableCell>
                    <TableCell className="text-ink">
                      {site.url ? (
                        <TenantLink url={site.url} />
                      ) : (
                        <span className="text-ink-muted">
                          No production deployment
                        </span>
                      )}
                    </TableCell>
                    <TableCell className="text-ink">
                      <When value={site.updated_at} />
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {sites.hasNextPage && (
            <Button
              variant="secondary"
              className="self-start"
              disabled={sites.isFetchingNextPage}
              onClick={() => void sites.fetchNextPage()}
            >
              {sites.isFetchingNextPage ? "Loading more…" : "Load more"}
            </Button>
          )}
        </>
      )}
    </div>
  );
}

function NewSiteButton({ project }: { project: string }) {
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  return (
    <>
      <Button ref={button} onClick={() => setOpen(true)}>
        <Plus aria-hidden="true" data-icon="inline-start" />
        New site
      </Button>
      <NewSiteDialog
        project={project}
        open={open}
        onOpenChange={setOpen}
        opener={button}
      />
    </>
  );
}
