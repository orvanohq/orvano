"use client";

import { Globe, Plus } from "lucide-react";
import Link from "next/link";
import { useSearchParams } from "next/navigation";
import { useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";
import { storageNav } from "@/shell/nav";

import { loadedBuckets, useBucketsQuery } from "./buckets";
import { NewBucketDialog } from "./new-bucket-dialog";
import { bucketHref } from "./routes";

/**
 * The Buckets panel of every Storage page (spec 0052, AC-7; the Tables panel's look): each bucket by name, the open one
 * marked, Load more past 50, and New bucket for developers and admins. Below `lg` it stacks above the content.
 */
export function BucketPanel({ project }: { project: string }) {
  const buckets = useBucketsQuery(project);
  const current = useSearchParams().get("bucket");
  const canChange = hasRole(useRole(), "developer");
  const [creating, setCreating] = useState(false);
  const newButton = useRef<HTMLButtonElement>(null);
  const list = loadedBuckets(buckets.data?.pages);

  return (
    <aside
      aria-label="Buckets"
      className="flex flex-col gap-1 border-b border-border bg-surface px-2 py-4 lg:w-56 lg:shrink-0 lg:border-r lg:border-b-0"
    >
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
            onClick={() => setCreating(true)}
          >
            <Plus aria-hidden="true" />
          </Button>
        )}
      </div>
      {buckets.isPending ? (
        <p aria-busy="true" className="px-2 text-small text-ink-muted">
          Loading buckets…
        </p>
      ) : buckets.isError ? (
        <p className="px-2 text-small text-ink-muted">
          The buckets could not be loaded.
        </p>
      ) : list.length === 0 ? (
        <p className="px-2 text-small text-ink-muted">No buckets yet.</p>
      ) : (
        <ul className="flex max-h-64 flex-col gap-0.5 overflow-y-auto lg:max-h-[calc(100svh-12rem)]">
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
                      : "text-ink hover:bg-surface-subtle",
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
          {buckets.isFetchingNextPage ? "Loading…" : "Load more"}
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
    </aside>
  );
}
