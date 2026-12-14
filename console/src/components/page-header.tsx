import type { ReactNode } from "react";

/**
 * The page `h1`, its one line description in ink-muted, and the page's actions at the right. Below 640px the title takes
 * its own row and the actions wrap under it (spec 0074, AC-24). The `h1` takes focus after a page change (AC-6).
 */
export function PageHeader({
  title,
  description,
  actions,
  titleId,
}: {
  title: string;
  description: ReactNode;
  actions?: ReactNode;
  /** For a section that names itself by its heading (`aria-labelledby`). */
  titleId?: string;
}) {
  return (
    <header className="flex flex-col gap-3 sm:flex-row sm:flex-wrap sm:items-start sm:justify-between sm:gap-4">
      <div className="flex min-w-0 flex-col gap-1">
        <h1
          id={titleId}
          tabIndex={-1}
          className="text-h1 break-words text-ink outline-none"
        >
          {title}
        </h1>
        <p className="text-body text-ink-muted">{description}</p>
      </div>
      {actions && (
        <div className="flex flex-wrap items-center gap-2 sm:shrink-0">
          {actions}
        </div>
      )}
    </header>
  );
}
