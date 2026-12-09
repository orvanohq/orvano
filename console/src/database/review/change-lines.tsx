import {
  AlertTriangle,
  Ban,
  Eye,
  Lock,
  OctagonAlert,
  Info,
} from "lucide-react";
import type { LucideIcon } from "lucide-react";

import type { MigrationOperation, MigrationWarning } from "@orvano/management";

import { Badge } from "@/components/ui/badge";

import { changeLine } from "../operations";

/** Each warning kind's label, badge colour and icon (spec 0034, AC-9); the word is always shown. */
const warningKinds: Record<
  string,
  {
    label: string;
    variant: "danger" | "warning" | "brand" | "neutral";
    icon: LucideIcon;
  }
> = {
  destructive: { label: "Destructive", variant: "danger", icon: Ban },
  breaking: { label: "Breaking", variant: "warning", icon: OctagonAlert },
  may_fail: { label: "May fail", variant: "warning", icon: AlertTriangle },
  locks: { label: "Locks table", variant: "neutral", icon: Lock },
  exposes: { label: "Exposes", variant: "danger", icon: Eye },
};

/** A warning kind as a badge with its icon and word; an unknown kind shows as its own text. */
export function WarningBadge({ kind }: { kind: string }) {
  const known = warningKinds[kind] ?? {
    label: kind,
    variant: "neutral" as const,
    icon: Info,
  };
  const Icon = known.icon;
  return (
    <Badge variant={known.variant}>
      <Icon aria-hidden="true" className="size-3" />
      {known.label}
    </Badge>
  );
}

/**
 * The diff of a migration (spec 0034, *Change lines*): one line per operation with its sign and a word for screen
 * readers, and the warnings that belong to it right under it.
 */
export function ChangeLines({
  operations,
  warnings,
}: {
  operations: readonly MigrationOperation[];
  warnings: readonly MigrationWarning[];
}) {
  return (
    <ol className="flex flex-col divide-y divide-border rounded-md border border-border bg-surface">
      {operations.map((op, index) => {
        const line = changeLine(op);
        const own = warnings.filter((w) => w.operation === index);
        return (
          <li key={index} className="flex flex-col gap-2 px-3 py-2">
            <div className="flex items-start gap-2">
              <span
                aria-hidden="true"
                className="w-4 shrink-0 text-center font-mono text-mono text-ink-muted"
              >
                {line.sign}
              </span>
              <span className="sr-only">
                Change {index + 1}, {line.word}:
              </span>
              <span className="min-w-0 font-mono text-mono-small break-words text-ink">
                {line.text}
              </span>
            </div>
            {own.length > 0 && (
              <ul className="flex flex-col gap-1.5 pl-6">
                {own.map((w, i) => (
                  <li
                    key={i}
                    className="flex flex-wrap items-start gap-2 text-small text-ink"
                  >
                    <WarningBadge kind={w.kind} />
                    <span className="min-w-0">{w.message}</span>
                  </li>
                ))}
              </ul>
            )}
          </li>
        );
      })}
    </ol>
  );
}

/** Warnings whose operation is not in the list (a server that numbers differently) still show, after the lines. */
export function StrayWarnings({
  count,
  warnings,
}: {
  count: number;
  warnings: readonly MigrationWarning[];
}) {
  const stray = warnings.filter((w) => w.operation < 0 || w.operation >= count);
  if (stray.length === 0) {
    return null;
  }
  return (
    <ul className="flex flex-col gap-1.5">
      {stray.map((w, i) => (
        <li
          key={i}
          className="flex flex-wrap items-start gap-2 text-small text-ink"
        >
          <WarningBadge kind={w.kind} />
          <span>{w.message}</span>
        </li>
      ))}
    </ul>
  );
}
