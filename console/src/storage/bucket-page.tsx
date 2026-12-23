import { ReadOnlyNote } from "@/components/read-only-note";
import { FolderX } from "lucide-react";
import {
  Link,
  usePathname,
  useRouter,
  useSearchParams,
} from "@/router/navigation";
import { useEffect, type ReactNode } from "react";
import { OrvanoApiError } from "orvano";

import type { Bucket } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { Button } from "@/components/ui/button";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { normalisePath, storageTabs } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { useBucket } from "./buckets";
import { bucketHref, storageHref } from "./routes";
import { SectionNav } from "@/components/section-nav";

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
    return (
      <div className="flex flex-col gap-4">
        <Heading name={name} />
        <TableSkeleton label="Loading the bucket" />
      </div>
    );
  }
  if (bucket.isError) {
    if (
      bucket.error instanceof OrvanoApiError &&
      bucket.error.code === "storage.bucket_not_found"
    ) {
      return <BucketNotFound project={project} name={name} />;
    }
    return (
      <div className="flex flex-col gap-4">
        <Heading name={name} />
        <LoadError error={bucket.error} retry={() => void bucket.refetch()} />
      </div>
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

/** The bucket's tab strip (spec 0074, AC-25): `SectionNav` over `storageTabs`. */
function BucketTabs({ project, bucket }: { project: string; bucket: string }) {
  const path = normalisePath(usePathname());
  return (
    <SectionNav
      label="Bucket pages"
      items={storageTabs.map((tab) => ({
        href: bucketHref(tab.route, project, bucket),
        label: tab.label,
        current: tab.route === path ? "page" : false,
      }))}
    />
  );
}
