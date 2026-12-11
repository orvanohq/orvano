"use client";

import { FolderX } from "lucide-react";
import Link from "next/link";
import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { useEffect, type ReactNode } from "react";
import { OrvanoApiError } from "orvano";

import type { Bucket } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/empty-state";
import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";
import { LoadFailed, MembersLoading } from "@/members/members-table";
import { normalisePath, storageTabs } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { useBucket } from "./buckets";
import { bucketHref, storageHref } from "./routes";

/** What a bucket tab gets: the project, the bucket and whether the person may change it. */
export type BucketTabProps = {
  project: string;
  bucket: Bucket;
  canChange: boolean;
};

/** The id of a bucket page's heading, which takes focus when a dialog has nothing better to return it to. */
export const bucketHeadingId = "bucket-heading";

/**
 * One bucket's page (spec 0052, AC-9): "Storage" over the bucket name, the tab strip and the tab. No `bucket` replaces
 * the address with the bucket list; a bucket the project does not have shows "Bucket not found".
 */
export function BucketPage({
  readOnlyNote,
  children,
}: {
  readOnlyNote?: string;
  children: (props: BucketTabProps) => ReactNode;
}) {
  const project = useGuardedProjectId();
  const name = useSearchParams().get("bucket");
  const router = useRouter();
  const canChange = hasRole(useRole(), "developer");
  const bucket = useBucket(project, name ?? "");

  useEffect(() => {
    if (!name) {
      router.replace(storageHref(project));
    }
  }, [name, project, router]);

  if (!name) {
    return null;
  }
  if (bucket.isPending) {
    return <MembersLoading label="Loading the bucket" />;
  }
  if (bucket.isError) {
    if (
      bucket.error instanceof OrvanoApiError &&
      bucket.error.code === "storage.bucket_not_found"
    ) {
      return <BucketNotFound project={project} name={name} />;
    }
    return (
      <LoadFailed error={bucket.error} retry={() => void bucket.refetch()} />
    );
  }

  return (
    <div className="flex flex-col gap-4">
      <header className="flex flex-wrap items-end gap-3">
        <Heading name={bucket.data.name} />
      </header>
      <BucketTabs project={project} bucket={bucket.data.name} />
      {!canChange && readOnlyNote && <ReadOnlyNote text={readOnlyNote} />}
      {children({ project, bucket: bucket.data, canChange })}
    </div>
  );
}

/** A bucket the project does not have (AC-9). */
export function BucketNotFound({
  project,
  name,
}: {
  project: string;
  name: string;
}) {
  return (
    <div className="flex flex-col gap-6">
      <Heading name={name} />
      <EmptyState
        icon={FolderX}
        title="Bucket not found"
        action={
          <Button variant="secondary" asChild>
            <Link href={storageHref(project)}>See all buckets</Link>
          </Button>
        }
      >
        This project has no bucket named {name}. It may have been deleted.
      </EmptyState>
    </div>
  );
}

function Heading({ name }: { name: string }) {
  return (
    <div className="flex min-w-0 flex-1 flex-col">
      <p className="text-caption font-medium text-ink-muted">Storage</p>
      <h1
        id={bucketHeadingId}
        tabIndex={-1}
        className="truncate font-mono text-h1 font-medium text-ink outline-none"
      >
        {name}
      </h1>
    </div>
  );
}

/** Moves focus to the bucket heading, when the control that opened a dialog is gone. */
export function focusBucketHeading() {
  document.getElementById(bucketHeadingId)?.focus();
}

/** The viewer's note (AC-21). */
export function ReadOnlyNote({ text }: { text: string }) {
  return (
    <p className="rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink">
      {text}
    </p>
  );
}

/** The tab strip: links with `aria-current`, the current one underlined, never colour alone. */
function BucketTabs({ project, bucket }: { project: string; bucket: string }) {
  const path = normalisePath(usePathname());
  return (
    <nav aria-label="Bucket pages" className="border-b border-border">
      <ul className="-mb-px flex gap-4">
        {storageTabs.map((tab) => {
          const current = tab.route === path;
          return (
            <li key={tab.route}>
              <Link
                href={bucketHref(tab.route, project, bucket)}
                aria-current={current ? "page" : undefined}
                className={cn(
                  "inline-flex h-9 items-center border-b-2 px-1 text-body font-medium outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2",
                  current
                    ? "border-brand text-ink"
                    : "border-transparent text-ink-muted hover:text-ink",
                )}
              >
                {tab.label}
              </Link>
            </li>
          );
        })}
      </ul>
    </nav>
  );
}
