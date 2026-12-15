import { useQueryClient } from "@tanstack/react-query";
import { OrvanoApiError } from "orvano";
import { useEffect, useRef, useState } from "react";

import type { SiteDeployment, SiteDeploymentId } from "@orvano/management";

import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";
import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";
import { When } from "@/components/when";
import { management } from "@/lib/api/transport";
import { LogView } from "@/lib/build-log/log-view";
import { useBuildLog } from "@/lib/build-log/use-build-log";

import { DeploymentStatus } from "../parts";
import {
  failureText,
  inProject,
  isActive,
  siteKey,
  sitesKey,
  sourceText,
  useDeployment,
} from "../sites";

/** The codes that mean the deployment or its site is gone (AC-7). */
const deploymentMissing = ["site_deployment.not_found", "site.not_found"];

/** Whether a deployment has a build log to read: every Next.js one, and any with lines. */
export function hasBuild(deployment: SiteDeployment): boolean {
  return deployment.kind === "nextjs" || deployment.log_lines > 0;
}

/**
 * The build log sheet at `?deployment=` (spec 0090, AC-7): the deployment's status, failure, source and times, and its
 * build log followed live until done through the shared reader (`src/lib/build-log/`). A static deployment says it has
 * no build; a missing one shows the not found state. When a followed build ends, the site and its list read again.
 */
export function DeploymentSheet({
  project,
  name,
  deployment,
  onClose,
  onCloseAutoFocus,
}: {
  project: string;
  name: string;
  deployment: string | null;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const client = useQueryClient();
  const [shown, setShown] = useState(deployment);
  if (deployment !== null && deployment !== shown) {
    setShown(deployment);
  }
  const info = useDeployment(project, name, deployment);
  const data = info.data;
  const missing =
    info.error instanceof OrvanoApiError &&
    (deploymentMissing.includes(info.error.code) ||
      info.error.code === "id.invalid" ||
      info.error.code === "id.wrong_type");
  const reads = data !== undefined && hasBuild(data) ? deployment : null;
  const log = useBuildLog(
    reads,
    (read, signal) =>
      management.siteDeployment.logs(
        name,
        (reads ?? "") as SiteDeploymentId,
        read,
        inProject(project, signal),
      ),
    deploymentMissing,
  );
  const notFound = missing || log.notFound;

  // A build that ends changes the site's production (promote on ready) and the list's status: read both again.
  const wasActive = useRef(false);
  const active = data !== undefined && isActive(data);
  useEffect(() => {
    if (wasActive.current && !active) {
      void client.invalidateQueries({ queryKey: siteKey(project, name) });
      void client.invalidateQueries({ queryKey: sitesKey(project) });
    }
    wasActive.current = active;
  }, [active, client, project, name]);

  return (
    <Sheet
      open={deployment !== null}
      onOpenChange={(next) => !next && onClose()}
    >
      <SheetContent
        side="right"
        className="w-full sm:max-w-3xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle className="font-mono break-all">
            {notFound ? "Deployment not found" : (shown ?? "Deployment")}
          </SheetTitle>
          <SheetDescription>
            {notFound
              ? `The site ${name} has no deployment with this ID. It may have been deleted.`
              : `A deployment of ${name} and its build log.`}
          </SheetDescription>
        </SheetHeader>
        {!notFound && (
          <div className="flex min-h-0 flex-1 flex-col gap-4 px-4 pb-6">
            {info.isPending && deployment !== null && (
              <Loading thing="the deployment" className="pt-4" />
            )}
            {info.isError && (
              <LoadError error={info.error} retry={() => void info.refetch()} />
            )}
            {data && <DeploymentFacts deployment={data} />}
            {data &&
              (hasBuild(data) ? (
                <LogView log={log} />
              ) : (
                <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
                  This deployment has no build: a static site serves the files
                  as they were uploaded.
                </p>
              ))}
          </div>
        )}
      </SheetContent>
    </Sheet>
  );
}

function DeploymentFacts({ deployment }: { deployment: SiteDeployment }) {
  return (
    <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 pt-4 text-small">
      <dt className="text-ink-muted">Status</dt>
      <dd>
        <DeploymentStatus status={deployment.status} />
      </dd>
      {deployment.failure && (
        <>
          <dt className="text-ink-muted">Failure</dt>
          <dd className="text-ink">
            {failureText(deployment.failure)}
            {deployment.failure.exit_code !== null &&
              deployment.failure.reason !== "exit_code" &&
              ` (exit ${deployment.failure.exit_code})`}
          </dd>
        </>
      )}
      <dt className="text-ink-muted">Source</dt>
      <dd className="text-ink break-all">{sourceText(deployment)}</dd>
      <dt className="text-ink-muted">Created</dt>
      <dd className="text-ink">
        <When value={deployment.created_at} />
      </dd>
      {deployment.started_at && (
        <>
          <dt className="text-ink-muted">Started</dt>
          <dd className="text-ink">
            <When value={deployment.started_at} />
          </dd>
        </>
      )}
      {deployment.finished_at && (
        <>
          <dt className="text-ink-muted">Finished</dt>
          <dd className="text-ink">
            <When value={deployment.finished_at} />
          </dd>
        </>
      )}
      {deployment.promote_on_ready && isActive(deployment) && (
        <>
          <dt className="text-ink-muted">Production</dt>
          <dd className="text-ink">Goes to production when ready</dd>
        </>
      )}
    </dl>
  );
}
