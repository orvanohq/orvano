import { Globe, Plus } from "lucide-react";
import { Link, useSearchParams } from "@/router/navigation";
import { useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";
import { storageNav } from "@/shell/nav";

import { loadedBuckets, useBucketsQuery } from "./buckets";
import { NewBucketDialog } from "./new-bucket-dialog";
import { bucketHref } from "./routes";
import { EmptyLine } from "@/components/states/empty-line";
import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";

/**
 * The Buckets panel of every Storage page (spec 0052, AC-7; the Tables panel's look): each bucket by name, the open one
 * marked, Load more past 50, and New bucket for developers and admins. It sits in the shell's panel column, or below 1024px in the picker's sheet (spec 0074).
 */
export function BucketPanel({ project }: { project: string }) {
  const buckets = useBucketsQuery(project);
  const current = useSearchParams().get("bucket");
  const canChange = hasRole(useRole(), "developer");
  const [creating, setCreating] = useState(false);
  const newButton = useRef<HTMLButtonElement>(null);
  const list = loadedBuckets(buckets.data?.pages);

  return (
    <nav aria-label="Buckets" className="flex flex-col gap-1 px-2 py-4">
      <div className="flex h-8 items-center gap-2 px-2">
        <h2 className="flex-1 text-caption font-medium text-ink-muted">
          Buckets
        </h2>
        {canChange && (
          <Button
            ref={newButton}
            variant="ghost"
            size="icon-sm"
            aria-label="New bucket"
            data-palette-opener="storage.new_bucket"
            onClick={() => setCreating(true)}
          >
            <Plus aria-hidden="true" />
          </Button>
        )}
      </div>
      {buckets.isPending ? (
        <Loading thing="buckets" className="px-2" />
      ) : buckets.isError ? (
        <LoadError
          compact
          error={buckets.error}
          retry={() => void buckets.refetch()}
        />
      ) : list.length === 0 ? (
        <EmptyLine className="px-2">No buckets yet.</EmptyLine>
      ) : (
        <ul className="flex flex-col gap-0.5">
          {list.map((bucket) => {
            const isCurrent = current === bucket.name;
            return (
              <li key={bucket.id}>
                <Link
                  href={bucketHref(
                    storageNav.files.route,
                    project,
                    bucket.name,
                  )}
                  aria-current={isCurrent ? "page" : undefined}
                  className={cn(
                    "flex h-8 items-center gap-2 rounded-md px-2 font-mono text-mono outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset",
                    isCurrent
                      ? "bg-brand-subtle text-brand-ink"
                      : "text-ink hover:bg-surface",
                  )}
                >
                  <span className="min-w-0 flex-1 truncate">{bucket.name}</span>
                  {bucket.public && (
                    <Globe
                      aria-label="Public"
                      role="img"
                      className="size-3.5 shrink-0"
                    />
                  )}
                </Link>
              </li>
            );
          })}
        </ul>
      )}
      {buckets.hasNextPage && (
        <Button
          variant="ghost"
          size="sm"
          className="justify-start"
          disabled={buckets.isFetchingNextPage}
          onClick={() => void buckets.fetchNextPage()}
        >
          {buckets.isFetchingNextPage ? "Loading more…" : "Load more"}
        </Button>
      )}
      {canChange && (
        <NewBucketDialog
          project={project}
          open={creating}
          onOpenChange={setCreating}
          opener={newButton}
        />
      )}
    </nav>
  );
}
