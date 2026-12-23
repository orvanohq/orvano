import { GitBranch } from "lucide-react";

import { Button } from "@/components/ui/button";
import { EmptyState } from "@/components/states/empty-state";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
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
import { Link } from "@/router/navigation";
import { sitesNav } from "@/shell/nav";

import { TenantLink, WordBadge } from "../parts";
import { deploymentHref, siteHref } from "../routes";
import { SitePage, type SiteTabProps } from "../site-page";
import { shortId, useAliases, useSiteLink } from "../sites";

/** The Previews tab (spec 0090, AC-8): the site's branch and pull request aliases, the stable preview addresses. */
export function PreviewsTab() {
  return (
    <SitePage>
      {(props) => <Previews key={props.site.id} {...props} />}
    </SitePage>
  );
}

function Previews({ project, site }: SiteTabProps) {
  const link = useSiteLink(project, site.name);
  const aliases = useAliases(project, site.name);

  return (
    <section aria-labelledby="previews-heading" className="flex flex-col gap-3">
      <h2 id="previews-heading" className="text-h2 text-ink">
        Previews
      </h2>
      <p className="text-small text-ink-muted">
        Every deployment has its own preview address, on the Deployments tab.
        Each branch and pull request GitHub deploys also gets a stable address
        that moves to its newest ready deployment.
      </p>
      {link.isPending || aliases.isPending ? (
        <TableSkeleton label="Loading the previews" columns={5} />
      ) : link.isError ? (
        <LoadError error={link.error} retry={() => void link.refetch()} />
      ) : aliases.isError ? (
        <LoadError error={aliases.error} retry={() => void aliases.refetch()} />
      ) : aliases.data.length === 0 ? (
        link.data === null ? (
          <EmptyState
            icon={GitBranch}
            title="No previews yet"
            action={
              <Button variant="secondary" asChild>
                <Link
                  href={siteHref(sitesNav.github.route, project, site.name)}
                >
                  Link a GitHub repository
                </Link>
              </Button>
            }
          >
            Previews come from GitHub: link a repository, and each branch and
            pull request gets its own address.
          </EmptyState>
        ) : (
          <EmptyState icon={GitBranch} title="No previews yet">
            {link.data.previews === "none"
              ? "This site's GitHub link makes no previews. Change it on the GitHub tab to deploy branches or pull requests."
              : "Push a branch or open a pull request in the linked repository, and its preview shows here."}
          </EmptyState>
        )
      ) : (
        <TableScroll label="Previews">
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>Label</TableHead>
                <TableHead>Kind</TableHead>
                <TableHead>Branch</TableHead>
                <TableHead>Address</TableHead>
                <TableHead>Deployment</TableHead>
                <TableHead>Updated</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {aliases.data.map((alias) => (
                <TableRow key={alias.label}>
                  <TableCell>
                    <span className="flex items-center gap-1.5">
                      <span className="font-mono text-mono">{alias.label}</span>
                      {alias.closed && <WordBadge>Closed</WordBadge>}
                    </span>
                  </TableCell>
                  <TableCell className="text-ink">
                    {alias.kind === "pull_request"
                      ? `Pull request #${alias.pull_request ?? ""}`
                      : alias.kind === "branch"
                        ? "Branch"
                        : alias.kind}
                  </TableCell>
                  <TableCell className="font-mono text-mono-small text-ink break-all">
                    {alias.branch}
                  </TableCell>
                  <TableCell>
                    {alias.url ? (
                      <TenantLink url={alias.url} />
                    ) : (
                      <span className="text-ink-muted">
                        Waiting for a ready deployment
                      </span>
                    )}
                  </TableCell>
                  <TableCell>
                    {alias.deployment_id ? (
                      <Link
                        href={deploymentHref(
                          project,
                          site.name,
                          alias.deployment_id,
                        )}
                        aria-label={`${shortId(alias.deployment_id)}, deployment of ${alias.label}`}
                        className="rounded-sm font-mono text-mono-small text-brand-ink underline underline-offset-2 outline-none focus-visible:ring-2 focus-visible:ring-ring"
                      >
                        {shortId(alias.deployment_id)}
                      </Link>
                    ) : (
                      <span className="text-ink-muted">None</span>
                    )}
                  </TableCell>
                  <TableCell className="text-ink">
                    <When value={alias.updated_at} />
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </TableScroll>
      )}
    </section>
  );
}
