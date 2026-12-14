import { FolderOpen, LayoutGrid, List, Search, Trash2 } from "lucide-react";
import { useRouter, useSearchParams } from "@/router/navigation";
import {
  useCallback,
  useEffect,
  useId,
  useMemo,
  useRef,
  useState,
} from "react";

import type { StorageEntry } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { storageNav } from "@/shell/nav";

import {
  BucketPage,
  focusBucketHeading,
  type BucketTabProps,
} from "../bucket-page";
import { bucketHref } from "../routes";
import { Breadcrumb } from "./breadcrumb";
import { browseKey, useBrowse } from "./browse";
import { DeleteFilesDialog } from "./delete-dialogs";
import type { Doomed } from "./delete-files";
import { EntryGrid, EntryTable, entryHref } from "./entry-views";
import { FileChanges } from "./file-changes";
import { FileSheet } from "./file-sheet";
import { useCopyLink } from "./link-actions";
import { RowMenu } from "./row-menu";
import { isFolder } from "./prefix";
import { useFilesView } from "./view-setting";
import {
  DropZone,
  UploadButton,
  type UploadTarget,
} from "../uploads/drop-zone";

/** How long the filter waits after typing stops (spec 0052, AC-9). */
const filterDelay = 300;

/** A folder's thumbnails ask for fresh links at most once a minute (AC-11). */
const refreshGap = 60_000;
const refreshedAt = new Map<string, number>();

/** The Files tab (spec 0052, AC-9 to AC-11). */
export function FilesTab() {
  return (
    <BucketPage readOnlyNote="You have read access. Developers and admins upload, change and delete files.">
      {(props) => <FilesBody {...props} />}
    </BucketPage>
  );
}

function FilesBody({ project, bucket }: BucketTabProps) {
  const params = useSearchParams();
  const router = useRouter();
  const rawPrefix = params.get("prefix") ?? "";
  const filter = params.get("filter") ?? "";
  const fileId = params.get("file");
  const [notice, setNotice] = useState<string | null>(null);
  const prefixOk = isFolder(rawPrefix);
  const prefix = prefixOk ? rawPrefix : "";

  // A prefix that is not a well formed folder is dropped with a notice, never repaired (AC-9).
  if (!prefixOk && notice === null) {
    setNotice(
      "The folder in the address was not a valid folder, so the bucket's top level is shown.",
    );
  }
  useEffect(() => {
    if (!prefixOk) {
      router.replace(bucketHref(storageNav.files.route, project, bucket.name));
    }
  }, [prefixOk, project, bucket.name, router]);

  const [view, setView] = useFilesView();
  const canUpload = hasRole(useRole(), "developer");
  const [dropProblem, setDropProblem] = useState<string | null>(null);
  const loaded = useBrowse(project, bucket.name, prefix, filter).data;
  const existing = useMemo(
    () =>
      new Set(
        (loaded?.pages ?? []).flatMap((page) =>
          page.data.filter((e) => e.kind === "file").map((e) => e.path),
        ),
      ),
    [loaded],
  );
  const target: UploadTarget = { project, bucket, folder: prefix, existing };

  return (
    <DropZone target={target} canUpload={canUpload} onProblem={setDropProblem}>
      <div
        role="status"
        aria-live="polite"
        className="flex flex-col gap-2 empty:hidden"
      >
        {notice && (
          <p className="rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink">
            {notice}
          </p>
        )}
        {dropProblem && (
          <p className="rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink">
            {dropProblem}
          </p>
        )}
      </div>
      <div className="flex flex-wrap items-center gap-3">
        <div className="min-w-0 flex-1">
          <Breadcrumb project={project} bucket={bucket.name} prefix={prefix} />
        </div>
        <FilterBox
          key={`${bucket.name}:${prefix}`}
          project={project}
          bucket={bucket.name}
          prefix={prefix}
          filter={filter}
        />
        <div
          role="group"
          aria-label="View"
          className="flex rounded-md border border-border"
        >
          <Button
            variant={view === "list" ? "secondary" : "ghost"}
            size="icon-sm"
            aria-label="List"
            aria-pressed={view === "list"}
            onClick={() => setView("list")}
          >
            <List aria-hidden="true" />
          </Button>
          <Button
            variant={view === "grid" ? "secondary" : "ghost"}
            size="icon-sm"
            aria-label="Grid"
            aria-pressed={view === "grid"}
            onClick={() => setView("grid")}
          >
            <LayoutGrid aria-hidden="true" />
          </Button>
        </div>
        {canUpload && (
          <UploadButton target={target} onProblem={setDropProblem} />
        )}
      </div>
      <Entries
        key={`${bucket.name}\n${prefix}\n${filter}`}
        project={project}
        bucket={bucket.name}
        prefix={prefix}
        filter={filter}
        view={view}
        canChange={canUpload}
      />
      <FileSheet
        project={project}
        bucket={bucket}
        fileId={fileId}
        actions={
          canUpload
            ? (file) => (
                <FileChanges
                  project={project}
                  bucket={bucket.name}
                  file={file}
                  onDeleted={() =>
                    router.replace(
                      bucketHref(storageNav.files.route, project, bucket.name, {
                        prefix,
                        filter,
                      }),
                      { scroll: false },
                    )
                  }
                />
              )
            : undefined
        }
        onClose={() =>
          router.replace(
            bucketHref(storageNav.files.route, project, bucket.name, {
              prefix,
              filter,
            }),
            { scroll: false },
          )
        }
        onCloseAutoFocus={(event, shownFile) => {
          // Focus goes back to the row or tile that opened the sheet, else to the heading (WCAG 2.4.3).
          event.preventDefault();
          const opener = shownFile
            ? document.querySelector<HTMLElement>(
                `[data-file-id="${CSS.escape(shownFile)}"]`,
              )
            : null;
          if (opener) {
            opener.focus();
          } else {
            focusBucketHeading();
          }
        }}
      />
    </DropZone>
  );
}

/** Narrows the folder by name start; kept in the address as `filter` once typing stops (AC-9). */
function FilterBox({
  project,
  bucket,
  prefix,
  filter,
}: {
  project: string;
  bucket: string;
  prefix: string;
  filter: string;
}) {
  const id = useId();
  const router = useRouter();
  const [text, setText] = useState(filter);
  const sent = useRef(filter);

  useEffect(() => {
    if (text === sent.current) {
      return;
    }
    const timer = window.setTimeout(() => {
      sent.current = text;
      router.replace(
        bucketHref(storageNav.files.route, project, bucket, {
          prefix,
          filter: text,
        }),
        { scroll: false },
      );
    }, filterDelay);
    return () => window.clearTimeout(timer);
  }, [text, project, bucket, prefix, router]);

  return (
    <div className="relative w-56">
      <label htmlFor={`${id}-filter`} className="sr-only">
        Filter by name start
      </label>
      <Search
        aria-hidden="true"
        className="pointer-events-none absolute top-1/2 left-2.5 size-4 -translate-y-1/2 text-ink-muted"
      />
      <Input
        id={`${id}-filter`}
        type="search"
        value={text}
        autoComplete="off"
        spellCheck={false}
        placeholder="Filter by name start"
        className="pl-8"
        onChange={(event) => setText(event.target.value)}
      />
    </div>
  );
}

function Entries({
  project,
  bucket,
  prefix,
  filter,
  view,
  canChange,
}: {
  project: string;
  bucket: string;
  prefix: string;
  filter: string;
  view: "list" | "grid";
  canChange: boolean;
}) {
  const browse = useBrowse(project, bucket, prefix, filter);
  // The selection lives as long as this folder and filter (the parent keys it); Load more keeps it (AC-10).
  const [selected, setSelected] = useState<ReadonlyMap<string, string>>(
    new Map(),
  );
  const [doomed, setDoomed] = useState<Doomed[] | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const deleteOpener = useRef<HTMLElement | null>(null);
  const { copy, view: copyView } = useCopyLink(project, bucket);
  const entries = browse.data?.pages.flatMap((page) => page.data) ?? [];
  const queryKey = JSON.stringify(browseKey(project, bucket, prefix, filter));
  const { refetch } = browse;

  const onStale = useCallback(() => {
    const last = refreshedAt.get(queryKey) ?? 0;
    if (Date.now() - last < refreshGap) {
      return false;
    }
    refreshedAt.set(queryKey, Date.now());
    void refetch();
    return true;
  }, [queryKey, refetch]);

  if (browse.isPending) {
    return <TableSkeleton label="Loading the files" />;
  }
  if (browse.isError && entries.length === 0) {
    return <LoadError error={browse.error} retry={() => void refetch()} />;
  }
  if (entries.length === 0) {
    return filter ? (
      <EmptyState icon={Search} title="No matches">
        No name in this folder starts with {filter}.
      </EmptyState>
    ) : prefix ? (
      <EmptyState icon={FolderOpen} title="This folder is empty">
        This folder is empty. Files you upload here create it.
      </EmptyState>
    ) : (
      <EmptyState icon={FolderOpen} title="This bucket is empty">
        Upload files to see them here. A name with slashes, such as
        avatars/ada.png, shows as folders.
      </EmptyState>
    );
  }

  const props = { project, bucket, prefix, filter, entries, onStale };
  const files = entries.filter((e) => e.kind === "file" && e.file);
  const selection = canChange
    ? {
        selected: new Set(selected.keys()),
        toggle: (entry: StorageEntry, on: boolean) => {
          const next = new Map(selected);
          if (on) {
            next.set(entry.file!.id, entry.path);
          } else {
            next.delete(entry.file!.id);
          }
          setSelected(next);
        },
        toggleAll: (on: boolean) =>
          setSelected(
            on ? new Map(files.map((e) => [e.file!.id, e.path])) : new Map(),
          ),
      }
    : undefined;
  const rowActions = (entry: StorageEntry) => (
    <RowMenu
      project={project}
      bucket={bucket}
      entry={entry}
      href={entryHref(project, bucket, entry, prefix, filter)}
      canChange={canChange}
      onCopy={(e) => void copy(e.file!, 3600)}
      onProblem={setProblem}
      onDelete={(e) => {
        deleteOpener.current = document.activeElement as HTMLElement | null;
        setDoomed([{ id: e.file!.id, name: e.path }]);
      }}
    />
  );
  return (
    <div className="flex flex-col gap-3">
      {selected.size > 0 && view === "list" && (
        <div className="flex flex-wrap items-center gap-2 rounded-md border border-border bg-surface-subtle px-3 py-2">
          <p className="text-small text-ink">
            {selected.size === 1
              ? "1 file selected"
              : `${selected.size} files selected`}
          </p>
          <Button
            size="sm"
            variant="destructive"
            onClick={(event) => {
              deleteOpener.current = event.currentTarget;
              setDoomed([...selected].map(([id, name]) => ({ id, name })));
            }}
          >
            <Trash2 aria-hidden="true" />
            Delete selected
          </Button>
          <Button
            size="sm"
            variant="ghost"
            onClick={() => setSelected(new Map())}
          >
            Clear selection
          </Button>
        </div>
      )}
      {problem && (
        <p role="alert" className="text-small text-danger-ink">
          {problem}
        </p>
      )}
      {copyView}
      {view === "grid" ? (
        <EntryGrid {...props} />
      ) : (
        <EntryTable {...props} selection={selection} rowActions={rowActions} />
      )}
      <DeleteFilesDialog
        project={project}
        bucket={bucket}
        files={doomed}
        onOpenChange={(open) => !open && setDoomed(null)}
        onDeleted={(ids) => {
          const next = new Map(selected);
          for (const id of ids) {
            next.delete(id);
          }
          setSelected(next);
        }}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          const back = deleteOpener.current;
          if (back?.isConnected) {
            back.focus();
          } else {
            focusBucketHeading();
          }
        }}
      />
      {browse.isError && (
        <LoadError
          error={browse.error}
          retry={() =>
            void (browse.hasNextPage ? browse.fetchNextPage() : refetch())
          }
        />
      )}
      {browse.hasNextPage && !browse.isError && (
        <Button
          variant="secondary"
          className="self-start"
          disabled={browse.isFetchingNextPage}
          onClick={() => void browse.fetchNextPage()}
        >
          {browse.isFetchingNextPage ? "Loading more…" : "Load more"}
        </Button>
      )}
    </div>
  );
}
