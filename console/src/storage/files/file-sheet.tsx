import { useState, type ReactNode } from "react";
import { OrvanoApiError } from "orvano";

import type { Bucket, StoredFile } from "@orvano/management";

import { CopyButton } from "@/components/copy-button";
import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";
import { LoadError } from "@/components/states/load-error";

import { formatBytesLong } from "../sizes";
import { useFile } from "./files";
import { CopyLinkMenu, DownloadButton } from "./link-actions";
import { FilePreview } from "./preview";
import { When } from "@/components/when";
import { Loading } from "@/components/states/loading";

function Row({ term, children }: { term: string; children: ReactNode }) {
  return (
    <>
      <dt className="text-ink-muted">{term}</dt>
      <dd className="flex min-w-0 items-start gap-1 break-words text-ink">
        {children}
      </dd>
    </>
  );
}

const mono = "min-w-0 break-all font-mono text-mono-small";

/**
 * The file sheet (spec 0052, AC-12, AC-13): opened by `?file=fil_…`, it shows the preview, the details and the read
 * actions; `actions` adds the changes for developers and admins.
 */
export function FileSheet({
  project,
  bucket,
  fileId,
  onClose,
  onCloseAutoFocus,
  actions,
}: {
  project: string;
  bucket: Bucket;
  fileId: string | null;
  onClose: () => void;
  /** Called with the file the sheet last showed, so focus can go back to its row. */
  onCloseAutoFocus: (event: Event, fileId: string | null) => void;
  actions?: (file: StoredFile) => ReactNode;
}) {
  // The last file shown stays while the sheet closes, so its content does not blank out mid animation.
  const [shown, setShown] = useState(fileId);
  if (fileId !== null && fileId !== shown) {
    setShown(fileId);
  }
  const query = useFile(project, bucket.name, shown);
  const file = query.data;
  const notFound =
    query.error instanceof OrvanoApiError &&
    (query.error.code === "storage.file_not_found" ||
      query.error.code === "id.invalid" ||
      query.error.code === "id.wrong_type");

  return (
    <Sheet open={fileId !== null} onOpenChange={(next) => !next && onClose()}>
      <SheetContent
        side="right"
        className="w-full sm:max-w-xl"
        onCloseAutoFocus={(event) => onCloseAutoFocus(event, shown)}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle className="break-all">
            {file?.name ?? (notFound ? "File not found" : "File")}
          </SheetTitle>
          <SheetDescription>
            {notFound
              ? `The bucket ${bucket.name} has no file with this ID. It may have been deleted.`
              : `A file in ${bucket.name}`}
          </SheetDescription>
        </SheetHeader>
        <div className="flex flex-col gap-6 overflow-y-auto px-4 pb-6">
          {query.isPending && shown !== null && (
            <Loading thing="the file" className="pt-4" />
          )}
          {query.isError && !notFound && (
            <div className="pt-4">
              <LoadError
                error={query.error}
                retry={() => void query.refetch()}
              />
            </div>
          )}
          {file && (
            <>
              <div className="pt-4">
                <FilePreview
                  project={project}
                  bucket={bucket.name}
                  file={file}
                />
              </div>
              <div className="flex flex-wrap items-start gap-2">
                <DownloadButton
                  project={project}
                  bucket={bucket.name}
                  file={file}
                />
                <CopyLinkMenu
                  project={project}
                  bucket={bucket.name}
                  file={file}
                  publicBucket={bucket.public}
                />
                {actions?.(file)}
              </div>
              <dl className="grid grid-cols-[auto_1fr] gap-x-6 gap-y-3 text-sm">
                <Row term="Name">
                  <span className={mono}>{file.name}</span>
                  <CopyButton value={file.name} label="Copy file name" />
                </Row>
                <Row term="ID">
                  <span className={mono}>{file.id}</span>
                  <CopyButton value={file.id} label="Copy file ID" />
                </Row>
                <Row term="Size">{formatBytesLong(file.size)}</Row>
                <Row term="Type">
                  <span className={mono}>{file.mime_type}</span>
                </Row>
                <Row term="SHA-256">
                  <span className={mono}>{file.sha256}</span>
                  <CopyButton value={file.sha256} label="Copy SHA-256" />
                </Row>
                <Row term="Owner">
                  {file.owner_id ? (
                    <>
                      <span className={mono}>{file.owner_id}</span>
                      <CopyButton value={file.owner_id} label="Copy owner ID" />
                    </>
                  ) : (
                    "No owner"
                  )}
                </Row>
                <Row term="Created">
                  <When value={file.created_at} />
                </Row>
                <Row term="Updated">
                  <When value={file.updated_at} />
                </Row>
              </dl>
              <div className="flex flex-col gap-2">
                <h3 className="text-h3 text-ink">Metadata</h3>
                <pre
                  tabIndex={0}
                  aria-label="File metadata"
                  className="max-h-64 overflow-auto rounded-md border border-border bg-surface-subtle p-3 font-mono text-mono-small text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring"
                >
                  {JSON.stringify(file.metadata, null, 2)}
                </pre>
              </div>
            </>
          )}
        </div>
      </SheetContent>
    </Sheet>
  );
}
