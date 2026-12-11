import { Check, ExternalLink, Minus } from "lucide-react";

import type { ColumnModel, DbRow } from "@orvano/management";

import { formatTime, formatUtc } from "@/audit-log/audit-events";
import { Badge } from "@/components/ui/badge";
import { cn } from "@/lib/utils";

import { fileLinkOf, kindOf, relationDisplay, type Expansion } from "./rows";

const mono = "font-mono text-mono-small";
const muted = `${mono} text-ink-muted`;

/** Whether `Date` can show the wire time: it parses and its year is 100 or later (AC-5). */
function showable(iso: string): boolean {
  const time = new Date(iso);
  return !Number.isNaN(time.getTime()) && time.getUTCFullYear() >= 100;
}

/** A time as local time in the audit log's format, with UTC as its title (AC-5). */
export function TimeValue({ iso }: { iso: string }) {
  if (!showable(iso)) {
    return <span className={mono}>{iso}</span>;
  }
  return (
    <time dateTime={iso} title={formatUtc(iso)} className="tabular-nums">
      {formatTime(iso)}
    </time>
  );
}

/**
 * One value by its column's type (AC-5, AC-6): `NULL` muted in mono for every type, text on one line (`wrap` lets the
 * sheet's read only list break it), numbers in tabular figures, a check or dash icon with the word for a boolean, local
 * time for a datetime, compact JSON in mono, a badge for an enum, a chip with the display value for a relation, and a
 * file's ID with an "Open" link when the row answered one (spec 0051, AC-17).
 */
export function CellValue({
  column,
  row,
  expansion,
  wrap = false,
}: {
  column: ColumnModel;
  row: DbRow;
  expansion?: Expansion;
  wrap?: boolean;
}) {
  const v = row[column.name];
  const line = wrap ? "break-words whitespace-pre-wrap" : "block truncate";
  if (v === null || v === undefined) {
    return <span className={muted}>NULL</span>;
  }
  switch (kindOf(column)) {
    case "text": {
      const text = String(v);
      if (text === "") {
        return <span className={muted}>&quot;&quot;</span>;
      }
      return (
        <span className={cn(line, "text-ink")}>
          {wrap ? text : text.replace(/[\r\n]+/g, " ")}
        </span>
      );
    }
    case "integer":
    case "decimal":
      return <span className="text-ink tabular-nums">{String(v)}</span>;
    case "boolean":
      return v === true ? (
        <span className="inline-flex items-center gap-1 align-middle text-ink">
          <Check aria-hidden="true" className="size-3.5" />
          true
        </span>
      ) : (
        <span className="inline-flex items-center gap-1 align-middle text-ink-muted">
          <Minus aria-hidden="true" className="size-3.5" />
          false
        </span>
      );
    case "datetime":
      return <TimeValue iso={String(v)} />;
    case "json":
      return (
        <span className={cn(mono, line, "text-ink")}>{JSON.stringify(v)}</span>
      );
    case "enum":
      return (
        <Badge variant="brand" className="align-middle">
          {String(v)}
        </Badge>
      );
    case "relation": {
      const id = String(v);
      const display = relationDisplay(row, expansion);
      return (
        <Badge
          title={id}
          className={cn(
            "max-w-56 align-middle",
            display === null && "font-mono text-mono-small",
          )}
        >
          <span className="truncate">{display ?? id}</span>
        </Badge>
      );
    }
    case "file": {
      const link = fileLinkOf(v);
      if (link === null) {
        return (
          <span className={cn(mono, "text-ink")}>{JSON.stringify(v)}</span>
        );
      }
      return <FileValue column={column.name} link={link} wrap={wrap} />;
    }
    default:
      return <span className={cn(mono, "text-ink")}>{String(v)}</span>;
  }
}

/** A file cell: its ID, and "Open" in a new tab when the row answered a link (no link: the file is gone or hidden). */
function FileValue({
  column,
  link,
  wrap,
}: {
  column: string;
  link: { id: string; url: string | null };
  wrap: boolean;
}) {
  return (
    <span className="inline-flex max-w-full items-center gap-2 align-middle">
      <span
        title={link.id}
        className={cn(mono, "text-ink", wrap ? "break-all" : "truncate")}
      >
        {link.id}
      </span>
      {link.url !== null ? (
        <a
          href={link.url}
          target="_blank"
          rel="noopener noreferrer"
          aria-label={`Open the ${column} file in a new tab`}
          className="inline-flex shrink-0 items-center gap-1 rounded-sm text-small text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
          onClick={(event) => event.stopPropagation()}
        >
          Open
          <ExternalLink aria-hidden="true" className="size-3.5" />
        </a>
      ) : (
        <span className="shrink-0 text-small text-ink-muted">No link</span>
      )}
    </span>
  );
}
