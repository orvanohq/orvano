import { Link } from "@/router/navigation";
import type { ReactNode } from "react";

import type { StorageEntry } from "@orvano/management";

import { Checkbox } from "@/components/ui/checkbox";
import {
  Table,
  TableBody,
  TableCaption,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import { storageNav } from "@/shell/nav";

import { bucketHref, folderHref } from "../routes";
import { formatBytes } from "../sizes";
import { entryKey } from "./browse";
import { Thumbnail } from "./thumbnail";
import { TypeIcon } from "./type-icon";
import { When } from "@/components/when";

/** What both views need: the entries, where they live, and the loader's stale link request. */
export type EntryViewProps = {
  project: string;
  bucket: string;
  prefix: string;
  filter: string;
  entries: StorageEntry[];
  onStale: (entry: StorageEntry) => boolean;
};

/** Where an entry goes: a folder opens (the filter clears), a file opens the sheet (AC-9, AC-10). */
export function entryHref(
  project: string,
  bucket: string,
  entry: StorageEntry,
  prefix: string,
  filter: string,
) {
  return entry.kind === "folder"
    ? folderHref(project, bucket, entry.path)
    : bucketHref(storageNav.files.route, project, bucket, {
        prefix,
        filter,
        file: entry.file?.id,
      });
}

const linkClass =
  "rounded-sm font-mono text-mono text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2";

/**
 * The List view (spec 0052, AC-10): a table with a caption; a select box on each file for developers and admins (never
 * on folders), the preview, name, size, type, updated and a row menu.
 */
export function EntryTable({
  project,
  bucket,
  prefix,
  filter,
  entries,
  onStale,
  selection,
  rowActions,
}: EntryViewProps & {
  selection?: {
    selected: ReadonlySet<string>;
    toggle: (entry: StorageEntry, on: boolean) => void;
    toggleAll: (on: boolean) => void;
  };
  rowActions?: (entry: StorageEntry) => ReactNode;
}) {
  const files = entries.filter((e) => e.kind === "file");
  const chosen = selection
    ? files.filter((e) => selection.selected.has(e.file!.id)).length
    : 0;
  const all = files.length > 0 && chosen === files.length;
  return (
    <TableScroll label="Files" className="max-h-[calc(100svh-16rem)]">
      <Table>
        <TableCaption className="sr-only">
          Folders and files in {bucket}/{prefix}
          {filter ? `, names starting with ${filter}` : ""}
        </TableCaption>
        <TableHeader className="sticky top-0 z-10">
          <TableRow>
            {selection && (
              <TableHead className="w-10">
                <Checkbox
                  aria-label={
                    all
                      ? `${files.length} loaded files selected`
                      : "Select every loaded file"
                  }
                  disabled={files.length === 0}
                  checked={all ? true : chosen > 0 ? "indeterminate" : false}
                  onCheckedChange={(on) => selection.toggleAll(on === true)}
                />
              </TableHead>
            )}
            <TableHead className="w-12">
              <span className="sr-only">Preview</span>
            </TableHead>
            <TableHead>Name</TableHead>
            <TableHead className="text-right">Size</TableHead>
            <TableHead>Type</TableHead>
            <TableHead>Updated</TableHead>
            {rowActions && (
              <TableHead className="w-12">
                <span className="sr-only">Actions</span>
              </TableHead>
            )}
          </TableRow>
        </TableHeader>
        <TableBody>
          {entries.map((entry) => {
            const file = entry.file;
            return (
              <TableRow key={entryKey(entry)}>
                {selection && (
                  <TableCell>
                    {file && (
                      <Checkbox
                        aria-label={`Select ${entry.name}`}
                        checked={selection.selected.has(file.id)}
                        onCheckedChange={(on) =>
                          selection.toggle(entry, on === true)
                        }
                      />
                    )}
                  </TableCell>
                )}
                <TableCell>
                  {file ? (
                    <Thumbnail
                      url={entry.thumbnail_url}
                      expiresAt={entry.thumbnail_expires_at}
                      mimeType={file.mime_type}
                      onStale={() => onStale(entry)}
                      className="size-8"
                    />
                  ) : (
                    <span className="flex size-8 items-center justify-center rounded-sm bg-surface-subtle text-ink-muted">
                      <TypeIcon kind="folder" className="size-4" />
                    </span>
                  )}
                </TableCell>
                <TableCell className="max-w-96">
                  <Link
                    href={entryHref(project, bucket, entry, prefix, filter)}
                    scroll={false}
                    data-file-id={entry.file?.id}
                    className={`${linkClass} block truncate`}
                  >
                    {entry.name}
                    {entry.kind === "folder" && "/"}
                  </Link>
                </TableCell>
                <TableCell className="text-right text-ink tabular-nums">
                  {file ? formatBytes(file.size) : "Folder"}
                </TableCell>
                <TableCell className="font-mono text-mono text-ink-muted">
                  {file?.mime_type}
                </TableCell>
                <TableCell className="whitespace-nowrap text-ink">
                  {file && <When value={file.updated_at} />}
                </TableCell>
                {rowActions && (
                  <TableCell>{file && rowActions(entry)}</TableCell>
                )}
              </TableRow>
            );
          })}
        </TableBody>
      </Table>
    </TableScroll>
  );
}

/** The Grid view (AC-10): tiles with the thumbnail or a type icon, and the name. No selection. */
export function EntryGrid({
  project,
  bucket,
  prefix,
  filter,
  entries,
  onStale,
}: EntryViewProps) {
  return (
    <ul
      aria-label={`Folders and files in ${bucket}/${prefix}`}
      className="grid grid-cols-[repeat(auto-fill,minmax(9rem,1fr))] gap-3"
    >
      {entries.map((entry) => (
        <li key={entryKey(entry)}>
          <Link
            href={entryHref(project, bucket, entry, prefix, filter)}
            scroll={false}
            data-file-id={entry.file?.id}
            className="flex flex-col gap-2 rounded-md border border-border bg-surface p-2 outline-none hover:bg-surface-subtle focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
          >
            {entry.file ? (
              <Thumbnail
                url={entry.thumbnail_url}
                expiresAt={entry.thumbnail_expires_at}
                mimeType={entry.file.mime_type}
                onStale={() => onStale(entry)}
                className="aspect-square w-full"
              />
            ) : (
              <span className="flex aspect-square w-full items-center justify-center rounded-sm bg-surface-subtle text-ink-muted">
                <TypeIcon kind="folder" className="size-1/2" />
              </span>
            )}
            <span className="truncate font-mono text-mono text-ink">
              {entry.name}
              {entry.kind === "folder" && "/"}
            </span>
            <span className="text-caption text-ink-muted">
              {entry.file ? formatBytes(entry.file.size) : "Folder"}
            </span>
          </Link>
        </li>
      ))}
    </ul>
  );
}
