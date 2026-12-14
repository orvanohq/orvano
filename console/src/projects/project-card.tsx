import { Link } from "@/router/navigation";
import type { Project } from "@orvano/management";

import { CopyButton } from "@/components/copy-button";
import { formatDate } from "@/members/members";
import { pages } from "@/router/pages";
import { projectHref } from "@/shell/project-id";

/**
 * One project on the Projects page (spec 0012, AC-15): the name as the card's one link to its Database page (spec 0074, AC-19), the full ID in
 * mono with a copy button outside the link, and the date it was created. No usage numbers or health badge yet.
 */
export function ProjectCard({ project }: { project: Project }) {
  return (
    <li className="flex min-w-0 flex-col gap-1 rounded-lg border border-border bg-surface p-4">
      <h2 className="min-w-0 text-h3 text-ink">
        <Link
          href={projectHref(pages.database.path, project.id)}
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
      <p className="text-caption text-ink-muted">
        Created {formatDate(project.created_at)}
      </p>
    </li>
  );
}

/** Skeleton cards while the first page loads. */
export function ProjectCardsLoading() {
  return (
    <div aria-busy="true" aria-live="polite" className="contents">
      <span className="sr-only">Loading projects</span>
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
