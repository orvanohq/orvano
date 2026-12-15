import { Globe2, Plus } from "lucide-react";
import { useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyLine } from "@/components/states/empty-line";
import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";
import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";
import { Link, usePathname, useSearchParams } from "@/router/navigation";
import { normalisePath, siteDomainsPage, sitesNav } from "@/shell/nav";

import { NewSiteDialog } from "./new-site-dialog";
import { domainsHref, siteHref } from "./routes";
import { loaded, useSitesQuery } from "./sites";

/**
 * The Sites panel of every Sites page (spec 0090, AC-1; the Functions panel's look): each site by name, the open one
 * marked, Load more past 50, New site for developers and admins, and the Domains link at the bottom.
 */
export function SitePanel({ project }: { project: string }) {
  const sites = useSitesQuery(project);
  const current = useSearchParams().get("site");
  const onDomains = normalisePath(usePathname()) === siteDomainsPage.route;
  const canChange = hasRole(useRole(), "developer");
  const [creating, setCreating] = useState(false);
  const newButton = useRef<HTMLButtonElement>(null);
  const list = loaded(sites.data?.pages);

  return (
    <nav aria-label="Sites" className="flex flex-col gap-1 px-2 py-4">
      <div className="flex h-8 items-center gap-2 px-2">
        <h2 className="flex-1 text-caption font-medium text-ink-muted">
          Sites
        </h2>
        {canChange && (
          <Button
            ref={newButton}
            variant="ghost"
            size="icon-sm"
            aria-label="New site"
            data-palette-opener="sites.new"
            onClick={() => setCreating(true)}
          >
            <Plus aria-hidden="true" />
          </Button>
        )}
      </div>
      {sites.isPending ? (
        <Loading thing="sites" className="px-2" />
      ) : sites.isError ? (
        <LoadError
          compact
          error={sites.error}
          retry={() => void sites.refetch()}
        />
      ) : list.length === 0 ? (
        <EmptyLine className="px-2">No sites yet.</EmptyLine>
      ) : (
        <ul className="flex flex-col gap-0.5">
          {list.map((site) => {
            const isCurrent = current === site.name && !onDomains;
            return (
              <li key={site.id}>
                <Link
                  href={siteHref(
                    sitesNav.deployments.route,
                    project,
                    site.name,
                  )}
                  aria-current={isCurrent ? "page" : undefined}
                  className={cn(
                    "flex h-8 items-center gap-2 rounded-md px-2 font-mono text-mono outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset",
                    isCurrent
                      ? "bg-brand-subtle text-brand-ink"
                      : "text-ink hover:bg-surface",
                  )}
                >
                  <span className="min-w-0 flex-1 truncate">{site.name}</span>
                </Link>
              </li>
            );
          })}
        </ul>
      )}
      {sites.hasNextPage && (
        <Button
          variant="ghost"
          size="sm"
          className="justify-start"
          disabled={sites.isFetchingNextPage}
          onClick={() => void sites.fetchNextPage()}
        >
          {sites.isFetchingNextPage ? "Loading more…" : "Load more"}
        </Button>
      )}
      <div className="mt-2 border-t border-border pt-2">
        <Link
          href={domainsHref(project)}
          aria-current={onDomains ? "page" : undefined}
          className={cn(
            "flex h-8 items-center gap-2 rounded-md px-2 text-body outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset",
            onDomains
              ? "bg-brand-subtle text-brand-ink"
              : "text-ink hover:bg-surface",
          )}
        >
          <Globe2 aria-hidden="true" className="size-4" />
          Domains
        </Link>
      </div>
      {canChange && (
        <NewSiteDialog
          project={project}
          open={creating}
          onOpenChange={setCreating}
          opener={newButton}
        />
      )}
    </nav>
  );
}
