import { CircleArrowUp, X } from "lucide-react";
import { useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { Button } from "@/components/ui/button";
import { pages } from "@/router/pages";
import { Link } from "@/router/navigation";

import {
  noticeShows,
  readDismissed,
  useUpdateStatusQuery,
  writeDismissed,
} from "./updates";

/**
 * The Projects page notice (spec 0095, AC-5): an admin sees it while a newer Orvano is out and its version is newer
 * than the one they dismissed. It shows nothing while the read is pending or failed; anyone else makes no call.
 */
export function UpdateNotice() {
  const isAdmin = hasRole(useRole(), "admin");
  const query = useUpdateStatusQuery(isAdmin);
  const [dismissed, setDismissed] = useState(readDismissed);
  const report = isAdmin ? query.data : undefined;
  const shows = noticeShows(report, dismissed);
  const text = shows
    ? `Orvano ${report.latest.version} is available. You run ${report.current_version}.`
    : "";

  return (
    <>
      <p role="status" className="sr-only">
        {text}
      </p>
      {shows && (
        <div className="flex flex-wrap items-center gap-3 rounded-md border border-border bg-brand-subtle p-3 text-small text-ink">
          <CircleArrowUp aria-hidden="true" className="size-4 shrink-0" />
          <p aria-hidden="true" className="flex-1">
            {text}
          </p>
          <Button asChild variant="secondary" size="sm">
            <Link href={`${pages.instanceSettings.path}#updates`}>
              See how to upgrade
            </Link>
          </Button>
          <Button
            type="button"
            variant="ghost"
            size="icon-sm"
            aria-label={`Dismiss the notice for Orvano ${report.latest.version}`}
            onClick={() => {
              writeDismissed(report.latest.version);
              setDismissed(report.latest.version);
            }}
          >
            <X aria-hidden="true" />
          </Button>
        </div>
      )}
    </>
  );
}
