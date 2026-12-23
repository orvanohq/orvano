import { hasRole, useRole } from "@/auth/roles";
import { useId } from "react";

import type { ProjectHealth } from "@orvano/management";

import { ConnectYourAiCard } from "@/ai/agents/connect-card";
import { copyOutcomeText, type CopyOutcome } from "@/components/copy-block";
import { CopyButton } from "@/components/copy-button";
import { Page } from "@/components/page";
import { PageHeader } from "@/components/page-header";
import { LoadError } from "@/components/states/load-error";
import { StatusDot } from "@/components/status-dot";
import { StatusRegion, useAnnounce } from "@/components/status-region";
import { ToggleGroup } from "@/components/toggle-group";
import { When } from "@/components/when";
import { useProject } from "@/projects/projects";
import {
  Link,
  usePathname,
  useRouter,
  useSearchParams,
} from "@/router/navigation";
import { serviceNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { issueHref, issueText } from "./health";
import { QuickStartSection } from "./quick-start";
import { UsageChart } from "./usage-chart";
import { UsageTiles, UsageTilesLoading } from "./usage-tiles";
import {
  readWindow,
  useProjectUsageQuery,
  windowLabels,
  windowQuery,
  type UsageWindow,
} from "./usage";

const item = serviceNav.overview;

const windows: UsageWindow[] = ["24h", "7d"];

/**
 * `/console/project/overview/` (spec 0084): how the project is doing (health, five tiles, the requests and errors
 * chart), how to connect an app to it, and how to connect an AI. Every role sees it; the guard has loaded the project.
 */
export function OverviewPage() {
  return (
    <StatusRegion>
      <Overview />
    </StatusRegion>
  );
}

function Overview() {
  const project = useGuardedProjectId();
  const details = useProject(project);
  const params = useSearchParams();
  const router = useRouter();
  const pathname = usePathname();
  const announce = useAnnounce();
  const { window: range, dropped } = readWindow(params);
  const usage = useProjectUsageQuery(project, range);
  const onCopied = (outcome: CopyOutcome) =>
    announce?.(copyOutcomeText[outcome]);
  const name = details.data?.name ?? item.title;
  // Its steps make a token or a sign in, which a viewer may not (spec 0098, AC-8).
  const canConnect = hasRole(useRole(), "developer");

  return (
    <Page width="full">
      <div className="flex flex-col gap-2">
        <PageHeader title={name} description={item.description} />
        <div className="flex min-w-0 items-center gap-1">
          <span className="min-w-0 font-mono text-mono-small break-all text-ink-muted">
            {project}
          </span>
          <CopyButton value={project} label={`Copy the ID of ${name}`} />
        </div>
      </div>
      {dropped && (
        <p
          role="status"
          className="rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink"
        >
          The page address had a window the page cannot use, so it shows the
          last 24 hours.
        </p>
      )}
      {usage.data && (
        <HealthLines
          health={usage.data.health}
          measured={usage.data.measured_at !== null}
          project={project}
        />
      )}
      <div className="flex flex-wrap items-center justify-between gap-3">
        <ToggleGroup
          label="Window"
          value={range}
          options={windows.map((value) => ({
            value,
            label: windowLabels[value],
          }))}
          onChange={(next) =>
            router.replace(`${pathname}?${windowQuery(project, next)}`, {
              scroll: false,
            })
          }
        />
        {usage.data && (
          <p className="text-small text-ink-muted">
            Counted up to about <When value={usage.data.until} />.
            {usage.data.measured_at && (
              <>
                {" "}
                Users and storage measured{" "}
                <When value={usage.data.measured_at} />.
              </>
            )}
          </p>
        )}
      </div>
      {usage.isPending ? (
        <UsageTilesLoading />
      ) : usage.isError ? (
        <LoadError error={usage.error} retry={() => void usage.refetch()} />
      ) : (
        <>
          <UsageTiles usage={usage.data} window={range} project={project} />
          <UsageChart hours={usage.data.hours} window={range} />
        </>
      )}
      <QuickStartSection project={project} onCopied={onCopied} />
      {canConnect && <ConnectYourAiCard project={project} />}
    </Page>
  );
}

const linkClass =
  "rounded-sm text-brand-ink underline underline-offset-4 outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2";

/**
 * The health lines (spec 0084, AC-15): `Healthy`, or one line per issue with its link. Status is in the words; the dot
 * only repeats it.
 */
function HealthLines({
  health,
  measured,
  project,
}: {
  health: ProjectHealth;
  measured: boolean;
  project: string;
}) {
  const id = useId();
  return (
    <section aria-labelledby={`${id}-title`} className="flex flex-col gap-1">
      <h2 id={`${id}-title`} className="sr-only">
        Health
      </h2>
      {health.issues.length === 0 ? (
        <p className="flex flex-wrap items-center gap-x-2 text-body">
          <StatusDot status="success">Healthy</StatusDot>
          {!measured && (
            <span className="text-small text-ink-muted">
              Webhooks and domains not checked yet.
            </span>
          )}
        </p>
      ) : (
        <ul className="flex flex-col gap-1">
          {health.issues.map((issue) => {
            const href = issueHref(issue, project);
            const text = issueText(issue);
            return (
              <li
                key={issue.kind}
                className="flex items-center gap-1.5 text-body text-ink"
              >
                <span
                  aria-hidden="true"
                  className="size-2 shrink-0 rounded-full bg-warning"
                />
                {href === null ? (
                  text
                ) : href.startsWith("http") ? (
                  <a href={href} className={linkClass}>
                    {text}
                  </a>
                ) : (
                  <Link href={href} className={linkClass}>
                    {text}
                  </Link>
                )}
              </li>
            );
          })}
        </ul>
      )}
    </section>
  );
}
