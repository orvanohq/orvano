import { TriangleAlert } from "lucide-react";

import { hasRole, useRole } from "@/auth/roles";
import { Button } from "@/components/ui/button";
import { pages } from "@/router/pages";
import { Link } from "@/router/navigation";

import {
  attentionCount,
  noticeMaxAge,
  useSetupChecksQuery,
} from "./setup-check";

/**
 * The Projects page notice (spec 0091, AC-21): an admin sees it while a required check needs attention. It reads an
 * answer up to five minutes old, and shows nothing while the read is pending or failed. Anyone else makes no call.
 */
export function SetupCheckNotice() {
  const isAdmin = hasRole(useRole(), "admin");
  const query = useSetupChecksQuery(noticeMaxAge, isAdmin);
  const count = isAdmin && query.data ? attentionCount(query.data) : 0;
  const text =
    count === 0
      ? ""
      : count === 1
        ? "1 setup check needs attention."
        : `${count} setup checks need attention.`;
  return (
    <>
      {/* Always mounted and empty until the count is known, so a screen reader hears it fill (an inserted, already
          filled region is often not announced). Absolutely placed, so the page's gap does not count it. */}
      <p role="status" className="sr-only">
        {text}
      </p>
      {count > 0 && (
        <div className="flex flex-wrap items-center gap-3 rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink">
          <TriangleAlert aria-hidden="true" className="size-4 shrink-0" />
          <p aria-hidden="true" className="flex-1">
            {text}
          </p>
          <Button asChild variant="secondary" size="sm">
            <Link href={pages.setupCheck.path}>Open setup check</Link>
          </Button>
        </div>
      )}
    </>
  );
}

/** Instance settings, Setup check (AC-20): one line and the link, for admins. */
export function SetupCheckSettingsSection() {
  return (
    <section
      aria-labelledby="setup-check-title"
      className="flex flex-wrap items-center justify-between gap-4 rounded-lg border border-border bg-surface p-4 sm:p-6"
    >
      <div className="flex min-w-0 flex-col gap-1">
        <h2 id="setup-check-title" className="text-h2 text-ink">
          Setup check
        </h2>
        <p className="text-body text-ink-muted">
          Check the domain, HTTPS, the function runner, the database, email and
          DNS for sites, each with its fix.
        </p>
      </div>
      <Button asChild variant="secondary">
        <Link href={pages.setupCheck.path}>Open setup check</Link>
      </Button>
    </section>
  );
}
