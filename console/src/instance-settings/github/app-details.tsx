"use client";

import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useRef, useState } from "react";
import { OrvanoApiError, OrvanoNetworkError } from "orvano";

import type {
  GitHubAppInfo,
  GitHubAppStatus,
  GitHubDeliveries,
  GitHubInstallation,
} from "@orvano/management";

import { FormAlert, type FormMessage } from "@/auth/form-problems";
import { formatSentTime } from "@/auth-email/emails";
import { StatusDot } from "@/components/status-dot";
import { TypeToConfirm } from "@/components/type-to-confirm";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import { formatAgo, formatDate } from "@/members/members";
import { LoadFailed, MembersLoading } from "@/members/members-table";

import {
  checkGitHubDeliveries,
  deleteGitHubApp,
  githubAppKey,
  githubInstallationsKey,
  useGitHubInstallationsQuery,
  withLastDelivery,
} from "./github";
import {
  CiNotice,
  Fact,
  PublicUrlCheck,
  TextLink,
  WebhookUrl,
} from "./notices";

/**
 * The GitHub App once made (spec 0066, AC-16): its name, owner and date, Install on GitHub, the installations and the
 * last delivery; for an admin, Check deliveries and Remove.
 */
export function AppDetails({
  status,
  app,
  isAdmin,
  onRemoved,
}: {
  status: GitHubAppStatus;
  app: GitHubAppInfo;
  isAdmin: boolean;
  onRemoved: (app: GitHubAppInfo) => void;
}) {
  return (
    <div className="flex flex-col gap-6">
      <dl className="flex flex-col gap-3">
        <Fact term="App">
          <TextLink href={app.html_url}>{app.name}</TextLink>
        </Fact>
        <Fact term="Owner">
          {app.owner}{" "}
          <span className="text-ink-muted">
            (
            {app.owner_type === "organization"
              ? "organization"
              : "personal account"}
            )
          </span>
        </Fact>
        <Fact term="Created">
          <time dateTime={app.created_at}>{formatDate(app.created_at)}</time>
        </Fact>
        <Fact term="Last delivery received">
          {status.last_delivery_at ? (
            <time
              dateTime={status.last_delivery_at}
              title={formatSentTime(status.last_delivery_at)}
            >
              {formatAgo(status.last_delivery_at)}
            </time>
          ) : (
            "None yet"
          )}
        </Fact>
        <WebhookUrl url={status.webhook_url} />
        <PublicUrlCheck check={status.public_url_check} />
      </dl>
      {status.public_url_check.result === "unreachable" && (
        <CiNotice title="GitHub cannot reach this instance, so pushes never arrive." />
      )}
      <Installations installUrl={app.install_url} />
      {isAdmin && <Deliveries />}
      {isAdmin && <RemoveApp app={app} onRemoved={onRemoved} />}
    </div>
  );
}

function Installations({ installUrl }: { installUrl: string }) {
  const id = useId();
  const query = useGitHubInstallationsQuery();
  const rows = query.data?.pages.flatMap((page) => page.data) ?? [];

  return (
    <div
      role="group"
      aria-labelledby={`${id}-title`}
      className="flex flex-col gap-3 border-t border-border pt-4"
    >
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="flex flex-col gap-1">
          <h3 id={`${id}-title`} className="text-body font-semibold text-ink">
            Installations
          </h3>
          <p className="text-small text-ink-muted">
            The accounts the App is installed on. Functions can link only the
            repositories an installation gives it.
          </p>
        </div>
        <Button asChild variant="secondary">
          <a href={installUrl}>Install on GitHub</a>
        </Button>
      </div>
      {query.isPending ? (
        <MembersLoading label="Loading installations" />
      ) : query.isError ? (
        <LoadFailed error={query.error} retry={() => void query.refetch()} />
      ) : rows.length === 0 ? (
        <p className="text-body text-ink-muted">
          The App is not installed anywhere yet. Install it on GitHub and pick
          the repositories to deploy from.
        </p>
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="Installations">
            <Table>
              <caption className="sr-only">
                Installations of the GitHub App
              </caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Account</TableHead>
                  <TableHead scope="col">Repositories</TableHead>
                  <TableHead scope="col">
                    <span className="sr-only">Manage</span>
                  </TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((installation) => (
                  <InstallationRow
                    key={installation.id}
                    installation={installation}
                  />
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {query.hasNextPage && (
            <div>
              <Button
                variant="secondary"
                disabled={query.isFetchingNextPage}
                onClick={() => void query.fetchNextPage()}
              >
                Load more
              </Button>
            </div>
          )}
        </div>
      )}
    </div>
  );
}

function InstallationRow({
  installation,
}: {
  installation: GitHubInstallation;
}) {
  return (
    <TableRow>
      <TableCell>
        <span className="font-medium text-ink">{installation.account}</span>{" "}
        <span className="text-ink-muted">
          (
          {installation.account_type === "organization"
            ? "organization"
            : "personal account"}
          )
        </span>
      </TableCell>
      <TableCell>
        {installation.repository_selection === "all"
          ? "All repositories"
          : "Selected repositories"}
      </TableCell>
      <TableCell className="text-right">
        <a
          href={installation.html_url}
          className="rounded-sm text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
        >
          Manage
          <span className="sr-only"> {installation.account} on GitHub</span>
        </a>
      </TableCell>
    </TableRow>
  );
}

type DeliveriesState =
  | { kind: "idle" }
  | { kind: "loaded"; answer: GitHubDeliveries }
  | { kind: "failed"; message: FormMessage };

/** Check deliveries (AC-12): GitHub's 10 newest deliveries, and the CI notice when none got through. Admins only. */
function Deliveries() {
  const id = useId();
  const client = useQueryClient();
  const [state, setState] = useState<DeliveriesState>({ kind: "idle" });
  const [busy, setBusy] = useState(false);

  const check = async () => {
    setBusy(true);
    try {
      const answer = await checkGitHubDeliveries();
      setState({ kind: "loaded", answer });
      client.setQueryData<GitHubAppStatus>(githubAppKey, (old) =>
        old ? withLastDelivery(old, answer.last_delivery_at) : old,
      );
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "github.app_not_configured"
      ) {
        void client.invalidateQueries({ queryKey: githubAppKey });
      }
      setState({ kind: "failed", message: problemMessage(error) });
    } finally {
      setBusy(false);
    }
  };

  const answer = state.kind === "loaded" ? state.answer : null;

  return (
    <div
      role="group"
      aria-labelledby={`${id}-title`}
      className="flex flex-col gap-3 border-t border-border pt-4"
    >
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="flex flex-col gap-1">
          <h3 id={`${id}-title`} className="text-body font-semibold text-ink">
            Deliveries
          </h3>
          <p className="text-small text-ink-muted">
            Ask GitHub for the App&apos;s 10 newest webhook deliveries and
            whether they reached this instance.
          </p>
        </div>
        <Button
          variant="secondary"
          disabled={busy}
          onClick={() => void check()}
        >
          {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
          {busy ? "Checking…" : "Check deliveries"}
        </Button>
      </div>
      <p role="status" className="text-small text-ink empty:sr-only">
        {answer === null
          ? ""
          : answer.reachable === true
            ? "GitHub reached this instance."
            : answer.reachable === false
              ? "None of GitHub's deliveries reached this instance."
              : "GitHub has sent no deliveries yet. A push or a new installation sends one."}
      </p>
      {state.kind === "failed" && <FormAlert message={state.message} />}
      {answer?.reachable === false && (
        <CiNotice title="GitHub's deliveries do not reach this instance." />
      )}
      {answer !== null && answer.data.length > 0 && (
        <TableScroll label="Deliveries">
          <Table>
            <caption className="sr-only">
              The GitHub App&apos;s newest webhook deliveries
            </caption>
            <TableHeader>
              <TableRow className="hover:bg-transparent">
                <TableHead scope="col">Time</TableHead>
                <TableHead scope="col">Event</TableHead>
                <TableHead scope="col">Result</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {answer.data.map((delivery, index) => (
                <TableRow key={`${delivery.delivered_at}-${index}`}>
                  <TableCell className="whitespace-nowrap text-ink-muted">
                    <time dateTime={delivery.delivered_at}>
                      {formatSentTime(delivery.delivered_at)}
                    </time>
                  </TableCell>
                  <TableCell className="font-mono text-small">
                    {delivery.event}
                  </TableCell>
                  <TableCell>
                    <StatusDot
                      status={
                        delivery.status_code >= 200 &&
                        delivery.status_code < 300
                          ? "success"
                          : "danger"
                      }
                    >
                      {deliveryResult(delivery.status_code, delivery.status)}
                    </StatusDot>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </TableScroll>
      )}
    </div>
  );
}

function deliveryResult(code: number, status: string): string {
  if (code === 0) {
    return status ? `Not delivered: ${status}` : "Not delivered";
  }
  return status ? `${code} ${status}` : String(code);
}

/** Remove (AC-4, AC-16): a typed confirm of the App's name; GitHub keeps its App until deleted there too. */
function RemoveApp({
  app,
  onRemoved,
}: {
  app: GitHubAppInfo;
  onRemoved: (app: GitHubAppInfo) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [open, setOpen] = useState(false);
  const [removing, setRemoving] = useState(false);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const removeButton = useRef<HTMLButtonElement>(null);

  const change = (next: boolean) => {
    if (removing) {
      return;
    }
    setMessage(null);
    setOpen(next);
  };

  const finish = async () => {
    onRemoved(app);
    client.removeQueries({ queryKey: githubInstallationsKey });
    await client.invalidateQueries({ queryKey: githubAppKey });
  };

  const confirm = async () => {
    setMessage(null);
    setRemoving(true);
    try {
      await deleteGitHubApp();
      await finish();
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "github.app_not_configured"
      ) {
        // Someone removed it already: the outcome is the same.
        await finish();
        return;
      }
      setRemoving(false);
      setMessage(problemMessage(error));
    }
  };

  return (
    <div
      role="group"
      aria-labelledby={`${id}-title`}
      className="flex flex-col gap-3 border-t border-border pt-4"
    >
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="flex flex-col gap-1">
          <h3 id={`${id}-title`} className="text-body font-semibold text-ink">
            Remove the App
          </h3>
          <p className="text-small text-ink-muted">
            Orvano forgets the App and its keys, and pushes stop deploying.
            Function links stay, for a new App on the same repositories.
          </p>
        </div>
        <Button
          ref={removeButton}
          variant="destructive"
          onClick={() => setOpen(true)}
        >
          Remove
        </Button>
      </div>
      <Dialog open={open} onOpenChange={change}>
        <DialogContent
          onCloseAutoFocus={(event) => {
            if (removeButton.current) {
              event.preventDefault();
              removeButton.current.focus();
            }
          }}
        >
          <DialogHeader>
            <DialogTitle>Remove {app.name}?</DialogTitle>
            <DialogDescription>
              Orvano deletes the App&apos;s keys and stops taking its pushes.
              The App stays on GitHub until you delete it there too.
            </DialogDescription>
          </DialogHeader>
          <TypeToConfirm
            resourceName={app.name}
            actionLabel={removing ? "Removing…" : "Remove App"}
            onConfirm={() => void confirm()}
          >
            <FormAlert message={message} />
          </TypeToConfirm>
        </DialogContent>
      </Dialog>
    </div>
  );
}

function problemMessage(error: unknown): FormMessage {
  if (error instanceof OrvanoApiError) {
    return { title: error.detail, body: error.hint };
  }
  if (error instanceof OrvanoNetworkError) {
    return {
      title: "Could not reach Orvano",
      body: "Check that the server is running and your connection works, then try again.",
    };
  }
  return { title: "Something went wrong", body: "Try again." };
}
