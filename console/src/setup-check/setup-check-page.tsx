import { useQueryClient } from "@tanstack/react-query";
import {
  Check,
  ExternalLink,
  Minus,
  ShieldCheck,
  TriangleAlert,
} from "lucide-react";
import { OrvanoApiError, OrvanoNetworkError } from "orvano";
import { useEffect, useRef, useState } from "react";

import type { SetupCheckItem, SetupCheckReport } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { useSession } from "@/auth/session";
import { copyOutcomeText, CopyBlock } from "@/components/copy-block";
import { Page } from "@/components/page";
import { PageHeader } from "@/components/page-header";
import { EmptyState } from "@/components/states/empty-state";
import { LoadError } from "@/components/states/load-error";
import { StatusRegion, useAnnounce } from "@/components/status-region";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { sendSmtpTest } from "@/instance-settings/smtp";
import { cn } from "@/lib/utils";
import { NewProjectDialog } from "@/projects/new-project-dialog";
import { useProjectsQuery } from "@/projects/projects";
import { pages } from "@/router/pages";
import { Link } from "@/router/navigation";

import {
  checkAgain,
  checkTitles,
  docsHref,
  offersCheckAgain,
  pageMaxAge,
  progressText,
  recordLine,
  statusOf,
  statusWords,
  useSetupChecksQuery,
  type CheckStatus,
} from "./setup-check";

/** The eight checks in the server's order, for the rows shown while the first run goes (AC-18). */
const order = [
  "domain",
  "https",
  "function_runner",
  "database",
  "admin",
  "smtp",
  "sites_dns",
  "github",
] as const;

const lead =
  "Your admin account is ready. Orvano checked the server; fix what's left, then create your first project.";

/**
 * `/console/setup-check/` (spec 0091, AC-17 to AC-20): the live setup checks, drawn as the `SetupCheck` mockup. Admins
 * only: anyone else gets a note and no call is made.
 */
export function SetupCheckPage() {
  const isAdmin = hasRole(useRole(), "admin");
  if (!isAdmin) {
    return (
      <Page width="form">
        <PageHeader
          title="Setup check"
          description="How this server is set up."
        />
        <EmptyState
          icon={ShieldCheck}
          title="Only admins can run the setup check."
        >
          Ask an admin of this instance to open it from Instance settings.
        </EmptyState>
      </Page>
    );
  }
  return (
    <StatusRegion>
      <SetupCheckView />
    </StatusRegion>
  );
}

function SetupCheckView() {
  const client = useQueryClient();
  const announce = useAnnounce();
  const query = useSetupChecksQuery(pageMaxAge, true);
  const [rechecking, setRechecking] = useState(false);
  const [recheckError, setRecheckError] = useState<unknown>(null);
  const announced = useRef<string | null>(null);

  // Say each finished run once, by its time (AC-18).
  const report = query.data;
  useEffect(() => {
    if (report && announced.current !== report.checked_at) {
      announced.current = report.checked_at;
      announce?.(`Checks finished: ${progressText(report)}.`);
    }
  }, [report, announce]);

  const recheck = async () => {
    setRechecking(true);
    setRecheckError(null);
    try {
      const fresh = await checkAgain(client);
      // Inside the server's 5 second interval the same run comes back, which the effect above never says again: say it
      // here, so every finished Check again is heard (AC-18).
      if (fresh.checked_at === announced.current) {
        announce?.(`Checks finished: ${progressText(fresh)}.`);
      }
    } catch (error) {
      setRecheckError(error);
    } finally {
      setRechecking(false);
    }
  };

  const allPassed = report !== undefined && report.passed === report.required;
  return (
    <Page width="form">
      <PageHeader
        title={allPassed ? "Your server is set up" : "Finish setting up Orvano"}
        description={lead}
      />
      {query.isError && !report ? (
        <LoadError error={query.error} retry={() => void query.refetch()} />
      ) : (
        <>
          <Progress
            report={report}
            rechecking={rechecking}
            onRecheck={recheck}
          />
          {recheckError !== null && (
            <LoadError error={recheckError} retry={() => void recheck()} />
          )}
          <ol
            aria-label="Setup checks"
            aria-busy={!report || rechecking}
            className="flex flex-col rounded-lg border border-border bg-surface"
          >
            {report
              ? report.checks.map((check, index) => (
                  <CheckRow
                    key={check.id}
                    check={check}
                    first={index === 0}
                    rechecking={rechecking}
                    onRecheck={recheck}
                  />
                ))
              : order.map((id, index) => (
                  <PendingRow key={id} id={id} first={index === 0} />
                ))}
          </ol>
          <Footer />
        </>
      )}
    </Page>
  );
}

function Progress({
  report,
  rechecking,
  onRecheck,
}: {
  report: SetupCheckReport | undefined;
  rechecking: boolean;
  onRecheck: () => Promise<void>;
}) {
  const value = report?.passed ?? 0;
  const max = report?.required ?? 0;
  const percent = max === 0 ? 0 : Math.round((value / max) * 100);
  const text = report ? progressText(report) : "Checking…";
  return (
    <div className="flex flex-wrap items-center gap-3">
      {!report && (
        <span role="status" className="sr-only">
          Loading the setup checks
        </span>
      )}
      <div
        role="progressbar"
        aria-label="Required checks passed"
        aria-valuemin={0}
        aria-valuemax={max}
        aria-valuenow={value}
        aria-valuetext={text}
        className="h-1.5 min-w-40 flex-1 overflow-hidden rounded-full bg-surface-subtle"
      >
        <div className="h-full bg-primary" style={{ width: `${percent}%` }} />
      </div>
      <span className="text-small text-ink-muted">{text}</span>
      <Button
        variant="secondary"
        size="sm"
        disabled={!report || rechecking}
        onClick={() => void onRecheck()}
      >
        {rechecking ? "Checking…" : "Check again"}
      </Button>
    </div>
  );
}

const icons: Record<CheckStatus, typeof Check> = {
  passed: Check,
  attention: TriangleAlert,
  optional: Minus,
};

const iconTone: Record<CheckStatus, string> = {
  passed: "bg-success-subtle text-ink",
  attention: "bg-warning-subtle text-ink",
  optional: "bg-surface-subtle text-ink-muted",
};

const badgeTone = {
  passed: "success",
  attention: "warning",
  optional: "neutral",
} as const;

function Row({
  first,
  children,
}: {
  first: boolean;
  children: React.ReactNode;
}) {
  return (
    <li
      className={cn(
        "flex flex-wrap items-start gap-3 p-4",
        !first && "border-t border-border",
      )}
    >
      {children}
    </li>
  );
}

function PendingRow({ id, first }: { id: string; first: boolean }) {
  return (
    <Row first={first}>
      <span
        aria-hidden="true"
        className="grid size-6 flex-none place-items-center rounded-full bg-surface-subtle"
      />
      <div className="min-w-0 flex-[1_1_320px]">
        <span className="font-medium text-ink">{checkTitles[id]}</span>
        <p className="mt-0.5 text-small text-ink-muted">Checking…</p>
      </div>
    </Row>
  );
}

function CheckRow({
  check,
  first,
  rechecking,
  onRecheck,
}: {
  check: SetupCheckItem;
  first: boolean;
  rechecking: boolean;
  onRecheck: () => Promise<void>;
}) {
  const status = statusOf(check);
  const Icon = icons[status];
  const title = checkTitles[check.id] ?? check.id;
  return (
    <Row first={first}>
      <span
        aria-hidden="true"
        className={cn(
          "grid size-6 flex-none place-items-center rounded-full",
          iconTone[status],
        )}
      >
        <Icon className="size-3.5" strokeWidth={2.5} />
      </span>
      <div className="flex min-w-0 flex-[1_1_320px] flex-col gap-2">
        <div>
          <div className="flex flex-wrap items-center gap-2">
            <h2 className="text-body font-medium text-ink">{title}</h2>
            <Badge variant={badgeTone[status]}>{statusWords[status]}</Badge>
          </div>
          <p className="mt-0.5 text-small text-ink-muted">{check.detail}</p>
        </div>
        {status !== "passed" && check.records.length > 0 && (
          <Records title={title} check={check} />
        )}
        {status !== "passed" && (
          <Fix check={check} rechecking={rechecking} onRecheck={onRecheck} />
        )}
      </div>
    </Row>
  );
}

function Records({ title, check }: { title: string; check: SetupCheckItem }) {
  const announce = useAnnounce();
  return (
    <CopyBlock
      text={check.records.map(recordLine).join("\n")}
      label={`${title} DNS records`}
      file="DNS records"
      onCopied={(outcome) => announce?.(copyOutcomeText[outcome])}
    />
  );
}

const linkButton = "secondary" as const;

function Fix({
  check,
  rechecking,
  onRecheck,
}: {
  check: SetupCheckItem;
  rechecking: boolean;
  onRecheck: () => Promise<void>;
}) {
  const title = checkTitles[check.id] ?? check.id;
  const howTo = (
    <Button asChild variant="link" size="sm" className="px-0">
      <a href={docsHref(check.id)} target="_blank" rel="noreferrer">
        How to fix<span className="sr-only"> {title} (opens in a new tab)</span>
        <ExternalLink aria-hidden="true" />
      </a>
    </Button>
  );
  const again = offersCheckAgain(check) && (
    <Button
      variant="secondary"
      size="sm"
      disabled={rechecking}
      onClick={() => void onRecheck()}
    >
      Check again<span className="sr-only"> ({title})</span>
    </Button>
  );

  let actions: React.ReactNode;
  switch (check.id) {
    case "admin":
      actions = (
        <Button asChild variant={linkButton} size="sm">
          <Link href={pages.members.path}>Open Members</Link>
        </Button>
      );
      break;
    case "smtp":
      actions =
        check.reason === "not_configured" ? (
          <Button asChild variant={linkButton} size="sm">
            <Link href={`${pages.instanceSettings.path}#email`}>
              Set up SMTP
            </Link>
          </Button>
        ) : (
          <SmtpFix />
        );
      break;
    case "github":
      actions = (
        <Button asChild variant={linkButton} size="sm">
          <Link href={`${pages.instanceSettings.path}#github`}>
            {check.reason === "not_connected"
              ? "Connect GitHub"
              : "Open GitHub settings"}
          </Link>
        </Button>
      );
      break;
    default:
      actions = (
        <>
          {again}
          {howTo}
        </>
      );
  }
  return <div className="flex flex-wrap items-center gap-2">{actions}</div>;
}

type TestResult =
  | { kind: "sent"; to: string }
  | { kind: "failed"; title: string; body: string | null };

/** "Send test email" to the signed in account, the answer inline in a polite region, and "Edit SMTP" (AC-19). */
function SmtpFix() {
  const email = useSession()?.account.email ?? null;
  const [sending, setSending] = useState(false);
  const [result, setResult] = useState<TestResult | null>(null);

  const send = async () => {
    if (!email) {
      return;
    }
    setSending(true);
    setResult(null);
    try {
      const sent = await sendSmtpTest(email);
      setResult({ kind: "sent", to: sent.to });
    } catch (error) {
      setResult(
        error instanceof OrvanoApiError
          ? { kind: "failed", title: error.detail, body: error.hint || null }
          : error instanceof OrvanoNetworkError
            ? { kind: "failed", title: "Could not reach Orvano", body: null }
            : { kind: "failed", title: "Something went wrong", body: null },
      );
    } finally {
      setSending(false);
    }
  };

  return (
    <div className="flex w-full flex-col gap-2">
      <div className="flex flex-wrap items-center gap-2">
        <Button
          variant="secondary"
          size="sm"
          disabled={sending || !email}
          onClick={() => void send()}
        >
          {sending ? "Sending…" : "Send test email"}
        </Button>
        <Button asChild variant={linkButton} size="sm">
          <Link href={`${pages.instanceSettings.path}#email`}>Edit SMTP</Link>
        </Button>
      </div>
      <div role="status" aria-live="polite" className="text-small text-ink">
        {result?.kind === "sent" && <p>Sent to {result.to}.</p>}
        {result?.kind === "failed" && (
          <p>
            {result.title}
            {result.body && (
              <span className="text-ink-muted"> {result.body}</span>
            )}
          </p>
        )}
      </div>
    </div>
  );
}

function Footer() {
  const projects = useProjectsQuery();
  const [creating, setCreating] = useState(false);
  const opener = useRef<HTMLButtonElement>(null);
  const none =
    projects.isSuccess && (projects.data.pages[0]?.data.length ?? 0) === 0;
  return (
    <div className="flex flex-wrap items-center gap-3">
      <span className="min-w-60 flex-1 text-small text-ink-muted">
        You can skip optional checks and come back from Instance settings.
      </span>
      {none ? (
        <Button ref={opener} onClick={() => setCreating(true)}>
          Create first project
        </Button>
      ) : (
        <Button asChild>
          <Link href={pages.projects.path}>Go to projects</Link>
        </Button>
      )}
      {none && (
        <NewProjectDialog
          open={creating}
          onOpenChange={setCreating}
          opener={opener}
        />
      )}
    </div>
  );
}
