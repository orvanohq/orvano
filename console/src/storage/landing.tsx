import { FolderOpen, Globe, Lock, Plus } from "lucide-react";
import { Link } from "@/router/navigation";
import { useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/empty-state";
import { Button } from "@/components/ui/button";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import { LoadFailed, MembersLoading } from "@/members/members-table";
import { storageNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { loadedBuckets, useBucketsQuery } from "./buckets";
import { NewBucketDialog } from "./new-bucket-dialog";
import { bucketHref } from "./routes";
import { formatBytes } from "./sizes";

const dateFormat = new Intl.DateTimeFormat("en-GB", {
  dateStyle: "medium",
  timeStyle: "short",
});

/** A date and time in the reader's zone. */
export function formatDate(text: string) {
  return dateFormat.format(new Date(text));
}

/** The Storage landing (spec 0052, AC-7): every bucket with its access, size limit, types and last change. */
export function StorageLanding() {
  const project = useGuardedProjectId();
  const buckets = useBucketsQuery(project);
  const canChange = hasRole(useRole(), "developer");
  const list = loadedBuckets(buckets.data?.pages);

  return (
    <div className="flex flex-col gap-4">
      <header className="flex flex-col">
        <h1 tabIndex={-1} className="text-h1 font-medium text-ink outline-none">
          Storage
        </h1>
        <p className="text-body text-ink-muted">
          Your project&apos;s buckets and the files in them.
        </p>
      </header>
      {buckets.isPending ? (
        <MembersLoading label="Loading the buckets" />
      ) : buckets.isError ? (
        <LoadFailed
          error={buckets.error}
          retry={() => void buckets.refetch()}
        />
      ) : list.length === 0 ? (
        <EmptyState
          icon={FolderOpen}
          title="No buckets yet"
          action={canChange ? <NewBucketButton project={project} /> : undefined}
        >
          A bucket holds your app&apos;s files, such as avatars or uploads, with
          its own size limit, types and rules.
          {!canChange && " Developers and admins create buckets."}
        </EmptyState>
      ) : (
        <>
          <TableScroll label="Buckets">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Bucket</TableHead>
                  <TableHead>Access</TableHead>
                  <TableHead className="text-right">Max file size</TableHead>
                  <TableHead>Allowed types</TableHead>
                  <TableHead>Updated</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {list.map((bucket) => (
                  <TableRow key={bucket.id}>
                    <TableCell>
                      <Link
                        href={bucketHref(
                          storageNav.files.route,
                          project,
                          bucket.name,
                        )}
                        className="rounded-sm font-mono text-mono text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
                      >
                        {bucket.name}
                      </Link>
                    </TableCell>
                    <TableCell className="text-ink">
                      <span className="inline-flex items-center gap-1.5">
                        {bucket.public ? (
                          <Globe aria-hidden="true" className="size-4" />
                        ) : (
                          <Lock aria-hidden="true" className="size-4" />
                        )}
                        {bucket.public ? "Public" : "Private"}
                      </span>
                    </TableCell>
                    <TableCell className="text-right text-ink tabular-nums">
                      {formatBytes(bucket.max_file_size)}
                    </TableCell>
                    <TableCell className="font-mono text-mono text-ink">
                      {bucket.allowed_mime_types.length === 0 ? (
                        <span className="font-sans text-body">Any type</span>
                      ) : (
                        bucket.allowed_mime_types.join(", ")
                      )}
                    </TableCell>
                    <TableCell className="text-ink">
                      {formatDate(bucket.updated_at)}
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {buckets.hasNextPage && (
            <Button
              variant="secondary"
              className="self-start"
              disabled={buckets.isFetchingNextPage}
              onClick={() => void buckets.fetchNextPage()}
            >
              {buckets.isFetchingNextPage ? "Loading…" : "Load more"}
            </Button>
          )}
        </>
      )}
    </div>
  );
}

function NewBucketButton({ project }: { project: string }) {
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  return (
    <>
      <Button ref={button} onClick={() => setOpen(true)}>
        <Plus aria-hidden="true" data-icon="inline-start" />
        New bucket
      </Button>
      <NewBucketDialog
        project={project}
        open={open}
        onOpenChange={setOpen}
        opener={button}
      />
    </>
  );
}
