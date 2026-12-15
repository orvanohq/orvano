import { useQueryClient } from "@tanstack/react-query";
import { Rocket, Upload } from "lucide-react";
import { useEffect, useRef, useState } from "react";

import type { SiteDeployment } from "@orvano/management";

import { CopyButton } from "@/components/copy-button";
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
import { ProblemAlert } from "@/functions/problem-alert";
import { isStale } from "@/functions/problems";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { usePaletteAction } from "@/palette/intent";
import { useRouter, useSearchParams } from "@/router/navigation";
import { sitesNav } from "@/shell/nav";

import {
  DeploymentStatus,
  ShortId,
  StatusLine,
  TenantLink,
  WordBadge,
} from "../parts";
import { deploymentHref, siteHref } from "../routes";
import { SitePage, focusSiteHeading, type SiteTabProps } from "../site-page";
import {
  bytesText,
  creatorText,
  failureText,
  isActive,
  loaded,
  promoteDeployment,
  shortId,
  siteKey,
  sitesKey,
  sourceText,
  isFromCommit,
  startedWaitMs,
  useDeploymentsQuery,
  useSiteSaved,
} from "../sites";
import { DeployDialog } from "./deploy-dialog";
import { DeploymentSheet, hasBuild } from "./log-sheet";

/** The Deployments tab (spec 0090, AC-4 to AC-7): Deploy, the deployments, Promote and the build log sheet. */
export function DeploymentsTab() {
  return (
    <SitePage readOnlyNote="You can read deployments and their build logs. Developers and admins deploy, promote and roll back.">
      {(props) => <Deployments key={props.site.id} {...props} />}
    </SitePage>
  );
}

function Deployments({ project, site, canChange }: SiteTabProps) {
  const router = useRouter();
  const params = useSearchParams();
  const deployment = params.get("deployment");
  // A GitHub Deploy now's commit (AC-10), shown only when it is one: the address is anyone's to write.
  const sent = params.get("started");
  const started = sent && /^[0-9a-f]{7,40}$/.test(sent) ? sent : null;
  const client = useQueryClient();
  const saved = useSiteSaved(project, site.name);
  const [deploying, setDeploying] = useState(false);
  const [promoting, setPromoting] = useState<SiteDeployment | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [status, setStatus] = useState(
    started
      ? `Started a deployment of commit ${started} from GitHub. It shows below once its download begins.`
      : "",
  );
  // The list reads again until the commit's deployment shows, for at most startedWaitMs.
  const [wait, setWait] = useState(() =>
    started ? { commit: started, since: Date.now() } : null,
  );
  const deployButton = useRef<HTMLButtonElement>(null);
  const opener = useRef<HTMLElement | null>(null);

  useEffect(() => {
    if (!wait) {
      return;
    }
    const timer = window.setTimeout(
      () => {
        setWait(null);
        setStatus(
          `Commit ${wait.commit} has not started a deployment yet. See the GitHub tab, or read this list again later.`,
        );
      },
      Math.max(0, startedWaitMs - (Date.now() - wait.since)),
    );
    return () => window.clearTimeout(timer);
  }, [wait]);

  const found = (d: SiteDeployment) => {
    if (!wait) {
      return;
    }
    setWait(null);
    setStatus(
      `Deployment ${shortId(d.id)} of commit ${wait.commit} started. Open it for its build log.`,
    );
    router.replace(siteHref(sitesNav.deployments.route, project, site.name), {
      scroll: false,
    });
  };
  // The command palette's Deploy to site opens the same dialog (spec 0090, AC-14).
  usePaletteAction("sites.deploy", () => setDeploying(true), {
    enabled: canChange,
    target: site.name,
  });

  const openSheet = (id: string, from: HTMLElement | null) => {
    opener.current = from;
    router.push(deploymentHref(project, site.name, id), { scroll: false });
  };

  const promote = async (d: SiteDeployment) => {
    setError(null);
    setStatus("");
    try {
      const next = await promoteDeployment(project, site.name, d.id);
      saved(next);
      setStatus(`Promoted ${shortId(d.id)}, now on production.`);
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
    <div className="flex flex-col gap-6">
      {canChange && (
        <div className="flex flex-wrap items-center gap-3">
          <Button
            ref={deployButton}
            data-palette-opener="sites.deploy"
            onClick={() => setDeploying(true)}
          >
            <Upload aria-hidden="true" data-icon="inline-start" />
            Deploy
          </Button>
          <p className="text-small text-ink-muted">
            Or run{" "}
            <code className="font-mono text-mono-small text-ink">
              orvano sites deploy {site.name}
            </code>{" "}
            from the {site.framework === "nextjs" ? "app's" : "built"} folder.
          </p>
        </div>
      )}
      <StatusLine text={status} />
      <ProblemAlert error={error} />
      <DeploymentsList
        project={project}
        name={site.name}
        isStatic={site.framework !== "nextjs"}
        previous={site.previous_production_deployment_id}
        canChange={canChange}
        waitFor={wait}
        onFound={found}
        onLog={(d, from) => openSheet(d.id, from)}
        onPromote={setPromoting}
      />
      {canChange && (
        <DeployDialog
          project={project}
          site={site}
          open={deploying}
          onOpenChange={setDeploying}
          opener={deployButton}
          onDeployed={(d, promoted) => {
            const short = shortId(d.id);
            if (isActive(d) || d.kind === "nextjs") {
              setStatus(
                promoted
                  ? `Building ${short}; it goes to production when ready.`
                  : `Building ${short}.`,
              );
              openSheet(d.id, deployButton.current);
            } else {
              setStatus(
                d.production
                  ? `Deployed ${short}, now on production.`
                  : d.url
                    ? `Deployed ${short}; preview at ${d.url}.`
                    : `Deployed ${short}.`,
              );
              deployButton.current?.focus();
            }
          }}
        />
      )}
      <ConfirmDialog
        open={promoting !== null}
        onOpenChange={(next) => !next && setPromoting(null)}
        title={`Promote ${promoting ? shortId(promoting.id) : ""}?`}
        description={
          site.url
            ? `Visitors to ${site.url} will see this deployment at once. You can roll back.`
            : "Production will serve this deployment at once. You can roll back."
        }
        action="Promote"
        onConfirm={async () => {
          if (promoting) {
            await promote(promoting);
          }
        }}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          focusSiteHeading();
        }}
      />
      <DeploymentSheet
        project={project}
        name={site.name}
        deployment={deployment}
        onClose={() =>
          router.replace(
            siteHref(sitesNav.deployments.route, project, site.name),
            { scroll: false },
          )
        }
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (opener.current?.isConnected) {
            opener.current.focus();
          } else {
            focusSiteHeading();
          }
          opener.current = null;
        }}
      />
    </div>
  );
}

function DeploymentsList({
  project,
  name,
  isStatic,
  previous,
  canChange,
  waitFor,
  onFound,
  onLog,
  onPromote,
}: {
  project: string;
  name: string;
  isStatic: boolean;
  previous: string | null;
  canChange: boolean;
  waitFor: { commit: string; since: number } | null;
  onFound: (d: SiteDeployment) => void;
  onLog: (d: SiteDeployment, from: HTMLElement | null) => void;
  onPromote: (d: SiteDeployment) => void;
}) {
  const query = useDeploymentsQuery(project, name, waitFor);
  const list = loaded(query.data?.pages);
  const started = waitFor
    ? list.find((d) => isFromCommit(d, waitFor.commit))
    : undefined;
  const report = useRef(onFound);
  useEffect(() => {
    report.current = onFound;
  });
  useEffect(() => {
    if (started) {
      report.current(started);
    }
  }, [started]);

  return (
    <section
      aria-labelledby="deployments-heading"
      className="flex flex-col gap-3"
    >
      <h2 id="deployments-heading" className="text-h2 text-ink">
        Deployments
      </h2>
      {query.isPending ? (
        <TableSkeleton label="Loading the deployments" columns={6} />
      ) : query.isError ? (
        <LoadError error={query.error} retry={() => void query.refetch()} />
      ) : list.length === 0 ? (
        <EmptyState icon={Rocket} title="Not deployed yet">
          {isStatic
            ? "Upload the built output folder as a zip, run orvano sites deploy, or link a GitHub repository to make the first deployment."
            : "Upload the app's source as a zip, run orvano sites deploy, or link a GitHub repository to make the first deployment."}
        </EmptyState>
      ) : (
        <>
          <TableScroll label="Deployments">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Deployment</TableHead>
                  <TableHead>Status</TableHead>
                  <TableHead>Source</TableHead>
                  <TableHead>Made by</TableHead>
                  <TableHead>Created</TableHead>
                  {isStatic && <TableHead>Size</TableHead>}
                  <TableHead>Preview</TableHead>
                  <TableHead>
                    <span className="sr-only">Actions</span>
                  </TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {list.map((d) => (
                  <TableRow key={d.id}>
                    <TableCell>
                      <div className="flex flex-wrap items-center gap-1.5">
                        <ShortId id={d.id} />
                        <CopyButton value={d.id} label={`Copy ${d.id}`} />
                        {d.production && (
                          <WordBadge tone="success">Production</WordBadge>
                        )}
                        {previous === d.id && <WordBadge>Previous</WordBadge>}
                      </div>
                    </TableCell>
                    <TableCell>
                      <div className="flex flex-col gap-0.5">
                        <DeploymentStatus status={d.status} />
                        {d.status === "failed" && d.failure && (
                          <span className="text-small text-ink-muted">
                            {failureText(d.failure)}
                          </span>
                        )}
                        {d.promote_on_ready && isActive(d) && (
                          <span className="text-small text-ink-muted">
                            Goes to production when ready
                          </span>
                        )}
                      </div>
                    </TableCell>
                    <TableCell className="max-w-64 text-ink break-all">
                      {sourceText(d)}
                    </TableCell>
                    <TableCell className="text-ink">
                      <span className="flex items-center gap-1.5">
                        {creatorText(d.created_by)}
                        {d.created_by.id && <ShortId id={d.created_by.id} />}
                      </span>
                    </TableCell>
                    <TableCell className="text-ink">
                      <When value={d.created_at} />
                    </TableCell>
                    {isStatic && (
                      <TableCell className="text-ink tabular-nums">
                        {bytesText(d.total_bytes)},{" "}
                        {d.file_count === 1
                          ? "1 file"
                          : `${d.file_count.toLocaleString()} files`}
                      </TableCell>
                    )}
                    <TableCell>
                      {d.url ? (
                        <TenantLink url={d.url}>Open</TenantLink>
                      ) : (
                        <span className="text-ink-muted">None</span>
                      )}
                    </TableCell>
                    <TableCell>
                      <div className="flex justify-end gap-2">
                        {hasBuild(d) && (
                          <Button
                            variant="secondary"
                            size="sm"
                            aria-label={`Build log of ${d.id}`}
                            onClick={(event) => onLog(d, event.currentTarget)}
                          >
                            Build log
                          </Button>
                        )}
                        {canChange && d.status === "ready" && !d.production && (
                          <Button
                            variant="secondary"
                            size="sm"
                            aria-label={`Promote ${d.id}`}
                            onClick={() => onPromote(d)}
                          >
                            Promote
                          </Button>
                        )}
                      </div>
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {query.hasNextPage && (
            <Button
              variant="secondary"
              className="self-start"
              disabled={query.isFetchingNextPage}
              onClick={() => void query.fetchNextPage()}
            >
              {query.isFetchingNextPage ? "Loading more…" : "Load more"}
            </Button>
          )}
        </>
      )}
    </section>
  );
}
