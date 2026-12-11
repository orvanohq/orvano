"use client";

import { Pencil, Plus, Trash2, User } from "lucide-react";

import type { RealtimeInspectorEvent } from "@orvano/management";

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

import { clockTime, summaryOf, type InspectorRow } from "./inspector";

function VerbIcon({ type }: { type: string }) {
  const Icon = type.endsWith(".created")
    ? Plus
    : type.endsWith(".deleted")
      ? Trash2
      : type.startsWith("user")
        ? User
        : Pencil;
  return <Icon aria-hidden="true" className="size-4 shrink-0 text-ink-muted" />;
}

/** The inspected events, newest first, with a divider where events were skipped (spec 0050, AC-13). */
export function InspectorTable({
  rows,
  onOpen,
}: {
  rows: InspectorRow[];
  onOpen: (event: RealtimeInspectorEvent, opener: HTMLElement) => void;
}) {
  return (
    <TableScroll label="Events, newest first" className="max-h-[36rem]">
      <Table>
        <caption className="sr-only">
          Live events of this project, newest first
        </caption>
        <TableHeader>
          <TableRow className="hover:bg-transparent">
            <TableHead scope="col">Time</TableHead>
            <TableHead scope="col">Event type</TableHead>
            <TableHead scope="col">Channel</TableHead>
            <TableHead scope="col">Summary</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {rows.map((row) =>
            row.kind === "gap" ? (
              <TableRow key={row.key} className="hover:bg-transparent">
                <TableCell
                  colSpan={4}
                  className="bg-surface-subtle text-center text-small text-ink"
                >
                  Events were skipped while the inspector was paused or behind
                </TableCell>
              </TableRow>
            ) : (
              <TableRow key={row.key}>
                <TableCell className="font-mono text-mono-small text-ink">
                  <Button
                    variant="link"
                    className="h-auto p-0 font-mono text-mono-small"
                    aria-label={`Show ${row.event.type} at ${clockTime(row.event.occurred_at)}`}
                    onClick={(e) => onOpen(row.event, e.currentTarget)}
                  >
                    {clockTime(row.event.occurred_at)}
                  </Button>
                </TableCell>
                <TableCell>
                  <span className="flex items-center gap-2 text-ink">
                    <VerbIcon type={row.event.type} />
                    {row.event.type}
                  </span>
                </TableCell>
                <TableCell className="font-mono text-mono-small text-ink">
                  {row.event.channels[0] ?? ""}
                </TableCell>
                <TableCell className="font-mono text-mono-small text-ink">
                  {summaryOf(row.event)}
                </TableCell>
              </TableRow>
            ),
          )}
        </TableBody>
      </Table>
    </TableScroll>
  );
}
