import type { ReactNode } from "react";

import type { GitHubPublicUrlCheck } from "@orvano/management";

import { CopyButton } from "@/components/copy-button";
import { StatusDot } from "@/components/status-dot";

import { ciDocsHref, publicUrlCheckStatus, updateAppDocsHref } from "./github";

/** A link in running text: underlined, so it never stands out by colour alone. */
export function TextLink({
  href,
  children,
}: {
  href: string;
  children: ReactNode;
}) {
  return (
    <a
      href={href}
      className="rounded-sm text-brand-ink underline underline-offset-4 outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
    >
      {children}
    </a>
  );
}

/**
 * The CI notice (spec 0066, AC-12, AC-16): GitHub cannot send this instance its pushes, so deploy from CI with the
 * CLI and an agent token instead.
 */
export function CiNotice({ title }: { title: string }) {
  return (
    <div className="flex flex-col gap-2 rounded-md border border-warning bg-warning-subtle p-4 text-small text-ink">
      <p className="font-semibold">{title}</p>
      <p>
        Deploy from CI instead: run{" "}
        <code className="font-mono text-mono-small">
          orvano functions deploy
        </code>{" "}
        in your workflow with an agent token in{" "}
        <code className="font-mono text-mono-small">ORVANO_TOKEN</code>.{" "}
        <TextLink href={ciDocsHref}>How to deploy from CI</TextLink>
      </p>
    </div>
  );
}

/**
 * The permission notice (spec 0087, AC-20): installations that have not accepted the pull requests permission still
 * deploy pushes and branch previews, but get no pull request alias or comment until their owner accepts it on GitHub.
 */
export function PullRequestNotice({
  installations,
}: {
  installations: readonly { id: number; account: string; html_url: string }[];
}) {
  if (installations.length === 0) {
    return null;
  }
  return (
    <div className="flex flex-col gap-2 rounded-md border border-warning bg-warning-subtle p-4 text-small text-ink">
      <p className="font-semibold">
        Pull request previews need a new permission
      </p>
      <p>
        Pushes still deploy and branch previews still work, but pull requests
        get no preview address or comment until the App has{" "}
        <span className="font-medium">Pull requests: read and write</span> and
        each installation accepts it on GitHub.{" "}
        <TextLink href={updateAppDocsHref}>How to update the App</TextLink>
      </p>
      <ul className="flex flex-col gap-1">
        {installations.map((installation) => (
          <li key={installation.id}>
            <TextLink href={installation.html_url}>
              Review the permissions of {installation.account} on GitHub
            </TextLink>
          </li>
        ))}
      </ul>
    </div>
  );
}

/** One label and value row of the section's facts. */
export function Fact({
  term,
  children,
}: {
  term: string;
  children: ReactNode;
}) {
  return (
    <div className="flex flex-col gap-1 sm:flex-row sm:items-baseline sm:gap-4">
      <dt className="shrink-0 text-small font-medium text-ink sm:w-44">
        {term}
      </dt>
      <dd className="min-w-0 text-body text-ink">{children}</dd>
    </div>
  );
}

/** The webhook URL GitHub sends pushes to, with a copy button. */
export function WebhookUrl({ url }: { url: string }) {
  return (
    <Fact term="Webhook URL">
      <span className="inline-flex items-center gap-1">
        <code className="font-mono text-mono break-all">{url}</code>
        <CopyButton value={url} label="Copy webhook URL" />
      </span>
    </Fact>
  );
}

/** The public URL check (AC-12) as a status in words, with its reason. */
export function PublicUrlCheck({ check }: { check: GitHubPublicUrlCheck }) {
  const { status, label } = publicUrlCheckStatus(check.result);
  return (
    <Fact term="Reachable from GitHub">
      <span className="flex flex-col gap-0.5">
        <StatusDot status={status}>{label}</StatusDot>
        <span className="text-small text-ink-muted">{check.reason}</span>
      </span>
    </Fact>
  );
}
