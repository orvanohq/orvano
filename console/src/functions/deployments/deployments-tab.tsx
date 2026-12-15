import { useQueryClient } from "@tanstack/react-query";
import { Rocket, Upload } from "lucide-react";
import { useRouter, useSearchParams } from "@/router/navigation";
import { useRef, useState } from "react";

import type { FunctionBuild, FunctionDeployment } from "@orvano/management";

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
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { functionsNav } from "@/shell/nav";

import {
  FunctionPage,
  focusFunctionHeading,
  type FunctionTabProps,
} from "../function-page";
import { functionKey, functionsKey, loaded } from "../functions";
import { ProblemAlert } from "../problem-alert";
import { isStale } from "../problems";
import { functionHref } from "../routes";
import { bytesText, durationText } from "../text";
import { BuildSheet, sourceText } from "./build-sheet";
import { BuildStatus } from "./build-status";
import {
  activateDeployment,
  cancelBuild,
  deleteBuild,
  deleteDeployment,
  deployBuild,
  isActive,
  useBuildsQuery,
  useDeploymentsQuery,
  useRefreshOnBuildEnd,
} from "./builds";
import { DeployDialog } from "./deploy-dialog";
import { When } from "@/components/when";
import { usePaletteAction } from "@/palette/intent";

/** The Deployments tab (spec 0068, AC-4 to AC-7): Deploy, the deployments, the builds and the build log sheet. */
export function DeploymentsTab() {
  return (
    <FunctionPage readOnlyNote="You can read deployments, builds and their logs. Developers and admins deploy, roll back and delete.">
      {(props) => <Deployments key={props.fn.id} {...props} />}
    </FunctionPage>
  );
}

/** A pending confirm: what it asks and what it runs. */
type Pending = {
  title: string;
  description: string;
  action: string;
  destructive: boolean;
  run: () => Promise<unknown>;
};

function Deployments({ project, fn, canChange }: FunctionTabProps) {
  const router = useRouter();
  const params = useSearchParams();
  const build = params.get("build");
  const client = useQueryClient();
  const [deploying, setDeploying] = useState(false);
  const [pending, setPending] = useState<Pending | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [status, setStatus] = useState("");
  const deployButton = useRef<HTMLButtonElement>(null);
  const opener = useRef<HTMLElement | null>(null);
  // The command palette's Deploy function opens the same dialog (spec 0088).
  usePaletteAction("functions.deploy", () => setDeploying(true), {
    enabled: canChange,
    target: fn.name,
  });

  const refresh = async () => {
    await Promise.all([
      client.invalidateQueries({ queryKey: functionKey(project, fn.name) }),
      client.invalidateQueries({ queryKey: functionsKey(project) }),
    ]);
  };

  const openBuild = (id: string) => {
    opener.current =
      document.activeElement instanceof HTMLElement
        ? document.activeElement
        : null;
    router.push(
      functionHref(functionsNav.deployments.route, project, fn.name, {
        build: id,
      }),
      { scroll: false },
    );
  };

  /** Runs a change: a status line on success, AC-19's rule on failure. */
  const change = async (run: () => Promise<unknown>, done: string) => {
    setError(null);
    setStatus("");
    try {
      await run();
      setStatus(done);
    } catch (failure) {
      setError(failure);
      if (!isStale(failure)) {
        return;
      }
    }
    await refresh();
  };

  return (
    <div className="flex flex-col gap-8">
      {canChange && (
        <div className="flex flex-wrap items-center gap-3">
          <Button ref={deployButton} onClick={() => setDeploying(true)}>
            <Upload aria-hidden="true" data-icon="inline-start" />
            Deploy
          </Button>
          <p className="text-small text-ink-muted">
            Or run{" "}
            <code className="font-mono text-mono-small text-ink">
              orvano functions deploy {fn.name}
            </code>{" "}
            from the function&apos;s folder.
          </p>
        </div>
      )}
      <p role="status" className="text-small text-ink empty:hidden">
        {status}
      </p>
      <ProblemAlert error={error} />
      <DeploymentsSection
        project={project}
        name={fn.name}
        canChange={canChange}
        onActivate={(d) =>
          void change(
            () => activateDeployment(project, fn.name, d.id),
            `Deployment ${d.id} is now active.`,
          )
        }
        onDelete={(d) =>
          setPending({
            title: "Delete this deployment?",
            description: `Deployment ${d.id} is removed; its build and image go too when nothing else uses them. This cannot be undone.`,
            action: "Delete deployment",
            destructive: true,
            run: () =>
              change(
                () => deleteDeployment(project, fn.name, d.id),
                `Deployment ${d.id} was deleted.`,
              ),
          })
        }
      />
      <BuildsSection
        project={project}
        name={fn.name}
        canChange={canChange}
        onLog={(b) => openBuild(b.id)}
        onCancel={(b) =>
          void change(
            () => cancelBuild(project, fn.name, b.id),
            `Build ${b.id} was canceled.`,
          )
        }
        onDeploy={(b) =>
          setPending({
            title: "Deploy this build?",
            description: `A deployment of build ${b.id} is made and becomes active at once. Calls go to it from now on.`,
            action: "Deploy build",
            destructive: false,
            run: () =>
              change(
                () => deployBuild(project, fn.name, b.id),
                `Build ${b.id} is now live.`,
              ),
          })
        }
        onDelete={(b) =>
          setPending({
            title: "Delete this build?",
            description: `Build ${b.id}, its log and its image are removed. This cannot be undone.`,
            action: "Delete build",
            destructive: true,
            run: () =>
              change(
                () => deleteBuild(project, fn.name, b.id),
                `Build ${b.id} was deleted.`,
              ),
          })
        }
      />
      {canChange && (
        <DeployDialog
          project={project}
          name={fn.name}
          open={deploying}
          onOpenChange={setDeploying}
          opener={deployButton}
          onStarted={(id) => {
            opener.current = deployButton.current;
            router.push(
              functionHref(functionsNav.deployments.route, project, fn.name, {
                build: id,
              }),
              { scroll: false },
            );
          }}
        />
      )}
      <ConfirmDialog
        open={pending !== null}
        onOpenChange={(next) => !next && setPending(null)}
        title={pending?.title ?? ""}
        description={pending?.description ?? ""}
        action={pending?.action ?? ""}
        destructive={pending?.destructive ?? false}
        onConfirm={async () => {
          await pending?.run();
        }}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          focusFunctionHeading();
        }}
      />
      <BuildSheet
        project={project}
        name={fn.name}
        build={build}
        onClose={() =>
          router.replace(
            functionHref(functionsNav.deployments.route, project, fn.name),
            { scroll: false },
          )
        }
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (opener.current?.isConnected) {
            opener.current.focus();
          } else {
            focusFunctionHeading();
          }
          opener.current = null;
        }}
      />
    </div>
  );
}

function DeploymentsSection({
  project,
  name,
  canChange,
  onActivate,
  onDelete,
}: {
  project: string;
  name: string;
  canChange: boolean;
  onActivate: (d: FunctionDeployment) => void;
  onDelete: (d: FunctionDeployment) => void;
}) {
  const query = useDeploymentsQuery(project, name);
  const list = loaded(query.data?.pages);
  const sorted = [
    ...list.filter((d) => d.active),
    ...list.filter((d) => !d.active),
  ];

  return (
    <section
      aria-labelledby="deployments-heading"
      className="flex flex-col gap-3"
    >
      <h2 id="deployments-heading" className="text-h2 text-ink">
        Deployments
      </h2>
      {query.isPending ? (
        <TableSkeleton label="Loading the deployments" />
      ) : query.isError ? (
        <LoadError error={query.error} retry={() => void query.refetch()} />
      ) : sorted.length === 0 ? (
        <EmptyState icon={Rocket} title="Not deployed yet">
          A deployment is a succeeded build that can take calls. Deploy an
          archive, run the CLI, or link a GitHub branch to make the first one.
        </EmptyState>
      ) : (
        <>
          <TableScroll label="Deployments">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Deployment</TableHead>
                  <TableHead>State</TableHead>
                  <TableHead>Build</TableHead>
                  <TableHead>Runtime</TableHead>
                  <TableHead>Created</TableHead>
                  <TableHead>Activated</TableHead>
                  {canChange && (
                    <TableHead>
                      <span className="sr-only">Actions</span>
                    </TableHead>
                  )}
                </TableRow>
              </TableHeader>
              <TableBody>
                {sorted.map((d) => (
                  <TableRow key={d.id}>
                    <TableCell className="font-mono text-mono-small text-ink">
                      {d.id}
                    </TableCell>
                    <TableCell className="text-ink">
                      {d.active ? (
                        <span className="rounded-sm bg-success-subtle px-1.5 py-0.5 text-caption font-medium text-ink">
                          Active
                        </span>
                      ) : (
                        <span className="text-ink-muted">Inactive</span>
                      )}
                    </TableCell>
                    <TableCell className="font-mono text-mono-small text-ink">
                      {d.build_id}
                    </TableCell>
                    <TableCell className="text-ink">
                      <span className="block">{d.runtime}</span>
                      <span className="block font-mono text-mono-small text-ink-muted">
                        {d.base_image}
                      </span>
                    </TableCell>
                    <TableCell className="text-ink">
                      <When value={d.created_at} />
                    </TableCell>
                    <TableCell className="text-ink">
                      {d.activated_at ? (
                        <When value={d.activated_at} />
                      ) : (
                        "Never"
                      )}
                    </TableCell>
                    {canChange && (
                      <TableCell>
                        {!d.active && (
                          <div className="flex justify-end gap-2">
                            <Button
                              variant="secondary"
                              size="sm"
                              onClick={() => onActivate(d)}
                              aria-label={`Make deployment ${d.id} active`}
                            >
                              Make active
                            </Button>
                            <Button
                              variant="ghost"
                              size="sm"
                              onClick={() => onDelete(d)}
                              aria-label={`Delete deployment ${d.id}`}
                            >
                              Delete
                            </Button>
                          </div>
                        )}
                      </TableCell>
                    )}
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
              {query.isFetchingNextPage
                ? "Loading more…"
                : "Load more deployments"}
            </Button>
          )}
        </>
      )}
    </section>
  );
}

function BuildsSection({
  project,
  name,
  canChange,
  onLog,
  onCancel,
  onDeploy,
  onDelete,
}: {
  project: string;
  name: string;
  canChange: boolean;
  onLog: (b: FunctionBuild) => void;
  onCancel: (b: FunctionBuild) => void;
  onDeploy: (b: FunctionBuild) => void;
  onDelete: (b: FunctionBuild) => void;
}) {
  const query = useBuildsQuery(project, name);
  const list = loaded(query.data?.pages);
  useRefreshOnBuildEnd(project, name, { builds: list });

  return (
    <section aria-labelledby="builds-heading" className="flex flex-col gap-3">
      <h2 id="builds-heading" className="text-h2 text-ink">
        Builds
      </h2>
      {query.isPending ? (
        <TableSkeleton label="Loading the builds" />
      ) : query.isError ? (
        <LoadError error={query.error} retry={() => void query.refetch()} />
      ) : list.length === 0 ? (
        <p className="rounded-md border border-border bg-surface px-4 py-6 text-center text-body text-ink-muted">
          No builds yet. Each upload, CLI deploy or GitHub push makes one.
        </p>
      ) : (
        <>
          <TableScroll label="Builds">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Build</TableHead>
                  <TableHead>Status</TableHead>
                  <TableHead>Source</TableHead>
                  <TableHead className="text-right">Size</TableHead>
                  <TableHead>Created</TableHead>
                  <TableHead className="text-right">Duration</TableHead>
                  <TableHead>Deploys</TableHead>
                  <TableHead>
                    <span className="sr-only">Actions</span>
                  </TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {list.map((b) => (
                  <TableRow key={b.id}>
                    <TableCell className="font-mono text-mono-small text-ink">
                      {b.id}
                    </TableCell>
                    <TableCell>
                      <BuildStatus status={b.status} />
                    </TableCell>
                    <TableCell className="max-w-64 truncate text-ink">
                      {sourceText(b)}
                    </TableCell>
                    <TableCell className="text-right text-ink tabular-nums">
                      {bytesText(b.source_bytes)}
                    </TableCell>
                    <TableCell className="text-ink">
                      <When value={b.created_at} />
                    </TableCell>
                    <TableCell className="text-right text-ink tabular-nums">
                      {b.duration_ms === null
                        ? "Not finished"
                        : durationText(b.duration_ms)}
                    </TableCell>
                    <TableCell className="text-ink">
                      {b.deployment_id ? "Deployed" : b.deploy ? "Yes" : "No"}
                    </TableCell>
                    <TableCell>
                      <div className="flex justify-end gap-2">
                        <Button
                          variant="secondary"
                          size="sm"
                          onClick={() => onLog(b)}
                          aria-label={`Log of build ${b.id}`}
                        >
                          Log
                        </Button>
                        {canChange && isActive(b) && (
                          <Button
                            variant="ghost"
                            size="sm"
                            onClick={() => onCancel(b)}
                            aria-label={`Cancel build ${b.id}`}
                          >
                            Cancel
                          </Button>
                        )}
                        {canChange &&
                          b.status === "succeeded" &&
                          !b.deployment_id && (
                            <Button
                              variant="secondary"
                              size="sm"
                              onClick={() => onDeploy(b)}
                              aria-label={`Deploy build ${b.id}`}
                            >
                              Deploy
                            </Button>
                          )}
                        {canChange && !isActive(b) && !b.deployment_id && (
                          <Button
                            variant="ghost"
                            size="sm"
                            onClick={() => onDelete(b)}
                            aria-label={`Delete build ${b.id}`}
                          >
                            Delete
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
              {query.isFetchingNextPage ? "Loading more…" : "Load more builds"}
            </Button>
          )}
        </>
      )}
    </section>
  );
}
