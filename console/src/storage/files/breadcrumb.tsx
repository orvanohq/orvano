import { ChevronRight } from "lucide-react";
import { Link } from "@/router/navigation";

import { folderHref } from "../routes";
import { foldersOf } from "./prefix";

/** The bucket, then each folder of the prefix, each a link; the last one is the current page (spec 0052, AC-9). */
export function Breadcrumb({
  project,
  bucket,
  prefix,
}: {
  project: string;
  bucket: string;
  prefix: string;
}) {
  const crumbs = [{ name: bucket, path: "" }, ...foldersOf(prefix)];
  return (
    <nav aria-label="Folder">
      <ol className="flex flex-wrap items-center gap-1 text-body">
        {crumbs.map((crumb, i) => {
          const last = i === crumbs.length - 1;
          return (
            <li key={crumb.path} className="flex items-center gap-1">
              {i > 0 && (
                <ChevronRight
                  aria-hidden="true"
                  className="size-4 text-ink-muted"
                />
              )}
              <Link
                href={folderHref(project, bucket, crumb.path)}
                aria-current={last ? "page" : undefined}
                className={
                  last
                    ? "rounded-sm font-mono text-mono font-medium text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring"
                    : "rounded-sm font-mono text-mono text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring"
                }
              >
                {crumb.name}
              </Link>
            </li>
          );
        })}
      </ol>
    </nav>
  );
}
