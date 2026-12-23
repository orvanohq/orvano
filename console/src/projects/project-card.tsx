import { Link } from "@/router/navigation";
import type { Project, ProjectUsageSummary } from "@orvano/management";

import { CopyButton } from "@/components/copy-button";
import { pages } from "@/router/pages";
import { projectHref } from "@/shell/project-id";
import { When } from "@/components/when";
import { StatusDot } from "@/components/status-dot";
import { formatCount, formatFull } from "@/overview/format";
import { healthSummary } from "@/overview/health";
import { formatBytes } from "@/storage/sizes";

/** A card's usage: the summary, still loading, or unavailable (spec 0084, AC-19). */
export type CardUsage =
  | { state: "loaded"; summary: ProjectUsageSummary | null }
  | { state: "loading" }
  | { state: "failed" };

/**
 * One project on the Projects page (spec 0012, AC-15): the name as the card's one link to its Overview (spec 0084,
 * AC-11), the full ID in mono with a copy button outside the link, the health line and three figures (spec 0084, AC-19,
 * the `Projects` mockup), and the date it was created.
 */
export function ProjectCard({
  project,
  usage,
}: {
  project: Project;
  usage: CardUsage;
}) {
  return (
    <li className="flex min-w-0 flex-col gap-1 rounded-lg border border-border bg-surface p-4">
      <h2 className="min-w-0 text-h3 text-ink">
        <Link
          href={projectHref(pages.overview.path, project.id)}
          className="block truncate rounded-sm outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:ring-offset-background"
        >
          {project.name}
        </Link>
      </h2>
      <div className="flex min-w-0 items-start gap-1">
        <span className="min-w-0 pt-1.5 font-mono text-mono-small break-all text-ink-muted">
          {project.id}
        </span>
        <CopyButton
          value={project.id}
          label={`Copy the ID of ${project.name}`}
        />
      </div>
      <CardFigures usage={usage} />
      <p className="text-caption text-ink-muted">
        Created <When value={project.created_at} />
      </p>
    </li>
  );
}

function Figure({
  label,
  value,
}: {
  label: string;
  value: { text: string; spoken: string } | null;
}) {
  return (
    <div className="flex min-w-0 flex-col">
      <dt className="text-small text-ink-muted">{label}</dt>
      <dd className="text-body font-medium text-ink tabular-nums">
        {value === null ? (
          <>
            <span aria-hidden="true">—</span>
            <span className="sr-only">not counted yet</span>
          </>
        ) : (
          <>
            <span aria-hidden="true">{value.text}</span>
            <span className="sr-only">{value.spoken}</span>
          </>
        )}
      </dd>
    </div>
  );
}

/** The health line and the three figures, or a skeleton line, or "Usage unavailable". */
function CardFigures({ usage }: { usage: CardUsage }) {
  if (usage.state === "loading") {
    return (
      <div
        aria-hidden="true"
        className="my-1 h-10 w-full animate-pulse rounded-sm bg-surface-subtle motion-reduce:animate-none"
      />
    );
  }
  if (usage.state === "failed" || usage.summary === null) {
    return <p className="text-small text-ink-muted">Usage unavailable</p>;
  }
  const { summary } = usage;
  const health = healthSummary(summary.health);
  const count = (value: number) => ({
    text: formatCount(value),
    spoken: formatFull(value),
  });
  return (
    <>
      <StatusDot status={health.status}>{health.text}</StatusDot>
      <dl className="grid grid-cols-3 gap-2 py-1">
        <Figure label="Requests · 24h" value={count(summary.requests)} />
        <Figure
          label="Users"
          value={
            summary.users_total === null ? null : count(summary.users_total)
          }
        />
        <Figure
          label="Storage"
          value={
            summary.storage_bytes === null
              ? null
              : {
                  text: formatBytes(summary.storage_bytes),
                  spoken: formatBytes(summary.storage_bytes),
                }
          }
        />
      </dl>
    </>
  );
}

/** Skeleton cards while the first page loads. */
export function ProjectCardsLoading() {
  return (
    <div aria-busy="true" className="contents">
      <span role="status" className="sr-only">
        Loading projects
      </span>
      <ul
        aria-hidden="true"
        className="grid gap-4 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-4"
      >
        {[0, 1, 2, 3].map((card) => (
          <li
            key={card}
            className="flex flex-col gap-2 rounded-lg border border-border bg-surface p-4"
          >
            <div className="h-5 w-2/3 animate-pulse rounded-sm bg-surface-subtle" />
            <div className="h-4 w-full animate-pulse rounded-sm bg-surface-subtle" />
            <div className="h-4 w-1/3 animate-pulse rounded-sm bg-surface-subtle" />
          </li>
        ))}
      </ul>
    </div>
  );
}
