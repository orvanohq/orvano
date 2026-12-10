"use client";

import { memo, useRef, useState } from "react";

import type { DbSqlResult } from "@orvano/management";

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

import { cellLimit } from "./sql";
import { ValueDialog, type FullValue } from "./value-dialog";

/** A value's first `cellLimit` characters (whole code points), or `null` when it is not longer than that. */
function cut(value: string): string | null {
  // A string of at most `cellLimit` code units has at most that many code points.
  if (value.length <= cellLimit) {
    return null;
  }
  const points = Array.from(value);
  return points.length > cellLimit ? points.slice(0, cellLimit).join("") : null;
}

/** One line of a value: line breaks show as spaces, so a row stays one line. */
const oneLine = (value: string) => value.replace(/\r\n|\r|\n/g, " ");

/**
 * The rows of a run (spec 0039, AC-21) in a focusable, labelled scroll region: a row number column from 1, then each
 * result column with its name and, under it, its type in muted text. `NULL` is muted italics with "null" for screen
 * readers; a value over 200 characters shows its start, `…` and a "Show full value" button that opens the whole value.
 */
export const ResultsGrid = memo(function ResultsGrid({
  result,
}: {
  result: DbSqlResult;
}) {
  const [shown, setShown] = useState<FullValue | null>(null);
  const opener = useRef<HTMLButtonElement | null>(null);

  return (
    <>
      <TableScroll label="Results" className="max-h-[60svh]">
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead className="w-12 text-right align-bottom">
                <span aria-hidden="true">#</span>
                <span className="sr-only">Row number</span>
              </TableHead>
              {result.columns.map((column, index) => (
                <TableHead key={index} className="py-1.5 align-bottom">
                  <span className="block font-mono text-mono-small font-medium text-ink">
                    {column.name}
                  </span>
                  <span className="block font-normal text-ink-muted">
                    {column.type}
                  </span>
                </TableHead>
              ))}
            </TableRow>
          </TableHeader>
          <TableBody>
            {result.rows.length === 0 ? (
              <TableRow className="hover:bg-transparent">
                <TableCell
                  colSpan={result.columns.length + 1}
                  className="text-small text-ink-muted"
                >
                  The query returned no rows.
                </TableCell>
              </TableRow>
            ) : (
              result.rows.map((row, r) => (
                <TableRow key={r}>
                  <TableCell className="text-right text-caption text-ink-muted tabular-nums">
                    {r + 1}
                  </TableCell>
                  {row.map((value, c) => (
                    <TableCell key={c} className="font-mono text-mono-small">
                      <Value
                        value={value}
                        onShow={(button) => {
                          opener.current = button;
                          setShown({
                            value: value ?? "",
                            column: result.columns[c]?.name ?? "",
                            row: r + 1,
                          });
                        }}
                      />
                    </TableCell>
                  ))}
                </TableRow>
              ))
            )}
          </TableBody>
        </Table>
      </TableScroll>
      <ValueDialog
        shown={shown}
        onClose={() => setShown(null)}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          opener.current?.focus();
        }}
      />
    </>
  );
});

function Value({
  value,
  onShow,
}: {
  value: string | null;
  onShow: (button: HTMLButtonElement) => void;
}) {
  if (value === null) {
    return (
      <span className="text-ink-muted italic">
        <span aria-hidden="true">NULL</span>
        <span className="sr-only">null</span>
      </span>
    );
  }
  const start = cut(value);
  if (start === null) {
    return <span className="text-ink">{oneLine(value)}</span>;
  }
  return (
    <span className="inline-flex items-center gap-2">
      <span className="text-ink">{oneLine(start)}…</span>
      <Button
        type="button"
        variant="secondary"
        size="sm"
        className="h-7 font-sans"
        onClick={(event) => onShow(event.currentTarget)}
      >
        Show full value
      </Button>
    </span>
  );
}
