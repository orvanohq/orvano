import { Loader2 } from "lucide-react";
import { useEffect, useRef, useState } from "react";

import { LoadError } from "@/components/states/load-error";
import { loadFailed } from "@/components/states/load-failed";
import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";

/** What `LoadMore` needs of an infinite query. */
export type MoreQuery = {
  data: unknown;
  error: unknown;
  isError: boolean;
  isFetchNextPageError: boolean;
  hasNextPage: boolean;
  isFetchingNextPage: boolean;
  fetchNextPage: () => unknown;
  refetch: () => unknown;
};

/**
 * The end of every list that loads by page (spec 0098, AC-10, AC-11). Render it always, under the rows: it shows
 * nothing until there is more to load, keeps focus while it loads, and says when a later page or a refresh failed while
 * the loaded rows stay. When its own click loaded the last page, the note that takes its place takes its focus.
 * `compact` fits the narrow area panels.
 */
export function LoadMore({
  query,
  label = "Load more",
  compact = false,
}: {
  query: MoreQuery;
  label?: string;
  compact?: boolean;
}) {
  const { hasNextPage, isFetchingNextPage: loading } = query;
  const [clicked, setClicked] = useState(false);
  const note = useRef<HTMLParagraphElement>(null);
  const ended = clicked && !hasNextPage && !loading && query.data !== undefined;
  useEffect(() => {
    if (
      ended &&
      (document.activeElement === document.body ||
        document.activeElement === null)
    ) {
      note.current?.focus();
    }
  }, [ended]);

  // Over an empty list the list itself shows the failure (`loadFailed`).
  const failed = query.isError && !loadFailed(query);
  return (
    <>
      {failed && (
        <LoadError
          compact
          error={query.error}
          retry={() =>
            void (query.isFetchNextPageError
              ? query.fetchNextPage()
              : query.refetch())
          }
        />
      )}
      {hasNextPage && (
        <Button
          type="button"
          variant={compact ? "ghost" : "secondary"}
          size={compact ? "sm" : "default"}
          className={cn(compact ? "justify-start" : "self-start")}
          aria-disabled={loading || undefined}
          onClick={(event) => {
            // Safari does not focus a clicked button, and the note must know this one had it.
            event.currentTarget.focus();
            setClicked(true);
            if (!loading) {
              void query.fetchNextPage();
            }
          }}
        >
          {loading && <Loader2 aria-hidden="true" className="animate-spin" />}
          {loading ? "Loading more…" : label}
        </Button>
      )}
      {ended && (
        <p
          ref={note}
          tabIndex={-1}
          className="text-small text-ink-muted outline-none"
        >
          Nothing more to load.
        </p>
      )}
    </>
  );
}
