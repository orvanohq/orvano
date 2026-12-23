import { useQueryClient } from "@tanstack/react-query";
import { useSearchParams } from "@/router/navigation";
import { Suspense, useEffect, useId, useRef, useState } from "react";

import type { GitHubAppInfo } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";
import { forgetSetupChecks } from "@/setup-check/setup-check";

import { AppDetails } from "./app-details";
import { CreateAppForm } from "./create-app-form";
import {
  callbackErrorText,
  githubInstallationsKey,
  useGitHubAppQuery,
} from "./github";
import { CiNotice, PublicUrlCheck, TextLink, WebhookUrl } from "./notices";

/** The query parameters GitHub's redirects bring back to this page (spec 0066, AC-3, AC-16). */
const returnParams = [
  "github",
  "github_error",
  "installation_id",
  "setup_action",
];

type Arrival = { kind: "created" } | { kind: "error"; reason: string } | null;

/**
 * Instance settings, GitHub (spec 0066, AC-16): the instance's GitHub App for push deploys. Every role reads it; only an
 * admin creates, checks or removes the App.
 */
export function GitHubSection() {
  const id = useId();
  return (
    <SettingsSection
      id={`${id}-title`}
      title="GitHub"
      description="Push to a linked branch and Orvano builds and deploys the function or site. This instance talks to GitHub through its own GitHub App, which reads only the repositories you install it on."
    >
      <Suspense fallback={<TableSkeleton label="Loading GitHub settings" />}>
        <GitHubContent />
      </Suspense>
    </SettingsSection>
  );
}

function GitHubContent() {
  const client = useQueryClient();
  const params = useSearchParams();
  const isAdmin = hasRole(useRole(), "admin");
  const query = useGitHubAppQuery();
  // Read once: the callback's outcome stays on screen after the address bar is cleaned.
  const [arrival] = useState<Arrival>(() => {
    if (params.get("github") === "created") {
      return { kind: "created" };
    }
    const reason = params.get("github_error");
    return reason !== null ? { kind: "error", reason } : null;
  });
  const [removed, setRemoved] = useState<GitHubAppInfo | null>(null);
  const removedNote = useRef<HTMLDivElement>(null);
  const installationId = params.get("installation_id");

  // GitHub's install redirect: read the installations again, then clean the address so a reload does not repeat it.
  useEffect(() => {
    if (installationId !== null) {
      void client.invalidateQueries({ queryKey: githubInstallationsKey });
    }
    // Back from GitHub with a new App: the setup check's github row changes (spec 0091, AC-19).
    if (arrival?.kind === "created") {
      forgetSetupChecks(client);
    }
    const url = new URL(window.location.href);
    if (returnParams.some((name) => url.searchParams.has(name))) {
      for (const name of returnParams) {
        url.searchParams.delete(name);
      }
      // Keep the router's entry state (its key and scroll position, spec 0074, AC-7).
      window.history.replaceState(
        window.history.state,
        "",
        url.pathname + url.search,
      );
    }
  }, [client, installationId, arrival]);

  useEffect(() => {
    if (removed) {
      removedNote.current?.focus();
    }
  }, [removed]);

  const status = query.data;
  const app = status?.app ?? null;

  return (
    <div className="flex flex-col gap-4">
      {arrival?.kind === "created" && app !== null && removed === null && (
        <p
          role="status"
          className="rounded-md border border-success bg-success-subtle p-3 text-small text-ink"
        >
          GitHub App created. Install it on the accounts whose repositories you
          want to deploy from.
        </p>
      )}
      {arrival?.kind === "error" && <ArrivalError reason={arrival.reason} />}
      {removed !== null && (
        <div
          ref={removedNote}
          tabIndex={-1}
          role="status"
          className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring"
        >
          <p className="font-semibold">
            {removed.name} is removed from Orvano.
          </p>
          <p>
            It still exists on GitHub.{" "}
            <TextLink href={removed.settings_url}>
              Delete it in the App&apos;s settings on GitHub
            </TextLink>{" "}
            too.
          </p>
        </div>
      )}
      {query.isPending ? (
        <TableSkeleton label="Loading GitHub settings" />
      ) : query.isError ? (
        <LoadError error={query.error} retry={() => void query.refetch()} />
      ) : status === undefined ? null : app !== null ? (
        <AppDetails
          status={status}
          app={app}
          isAdmin={isAdmin}
          onRemoved={setRemoved}
        />
      ) : (
        <div className="flex flex-col gap-6">
          <p className="text-body text-ink">
            {isAdmin
              ? "No GitHub App is set up yet. Create one below; it takes a minute on GitHub."
              : "No GitHub App is set up yet. An admin creates it here."}
          </p>
          <dl className="flex flex-col gap-3">
            <WebhookUrl url={status.webhook_url} />
            <PublicUrlCheck check={status.public_url_check} />
          </dl>
          {isAdmin ? (
            <CreateAppForm check={status.public_url_check} />
          ) : status.public_url_check.result === "unreachable" ? (
            <CiNotice title="GitHub cannot reach this instance, so it cannot send pushes here." />
          ) : null}
        </div>
      )}
    </div>
  );
}

function ArrivalError({ reason }: { reason: string }) {
  const { title, body } = callbackErrorText(reason);
  return (
    <div
      role="alert"
      className="flex flex-col gap-1 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink"
    >
      <p className="font-semibold">{title}</p>
      <p>{body}</p>
    </div>
  );
}
