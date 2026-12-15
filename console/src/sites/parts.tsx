import {
  CircleCheck,
  CircleSlash,
  CircleX,
  Clock,
  ExternalLink,
  Loader2,
} from "lucide-react";
import type { ReactNode } from "react";

import {
  Tooltip,
  TooltipContent,
  TooltipTrigger,
} from "@/components/ui/tooltip";
import { cn } from "@/lib/utils";

import { deploymentStatusText, shortId, tenantUrl } from "./sites";

/**
 * A tenant address (spec 0090, AC-1): a link that opens in a new tab without an opener only when it starts with
 * `http://` or `https://`; anything else is plain text. `children` replaces the address as the link text.
 */
export function TenantLink({
  url,
  children,
  className,
}: {
  url: string;
  children?: ReactNode;
  className?: string;
}) {
  const safe = tenantUrl(url);
  if (!safe) {
    return (
      <span className={cn("font-mono text-mono-small break-all", className)}>
        {children ?? url}
      </span>
    );
  }
  return (
    <a
      href={safe}
      target="_blank"
      rel="noopener noreferrer"
      className={cn(
        "inline-flex items-center gap-1 rounded-sm font-mono text-mono-small break-all text-brand-ink underline underline-offset-2 outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2",
        className,
      )}
    >
      {children ?? safe}
      <ExternalLink aria-hidden="true" className="size-3 shrink-0" />
      <span className="sr-only">(opens in a new tab)</span>
    </a>
  );
}

/**
 * A prefixed ID in its short form (spec 0090, AC-3, AC-5): its prefix and first 8 characters, the full ID in a tooltip
 * and in the accessible text.
 */
export function ShortId({ id, className }: { id: string; className?: string }) {
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <span
          tabIndex={0}
          className={cn(
            "rounded-sm font-mono text-mono-small text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring",
            className,
          )}
        >
          <span aria-hidden="true">{shortId(id)}</span>
          <span className="sr-only">{id}</span>
        </span>
      </TooltipTrigger>
      <TooltipContent>{id}</TooltipContent>
    </Tooltip>
  );
}

/** A deployment's status as an icon and words (AC-5), never colour alone. */
export function DeploymentStatus({ status }: { status: string }) {
  const Icon =
    status === "ready"
      ? CircleCheck
      : status === "failed"
        ? CircleX
        : status === "expired"
          ? CircleSlash
          : status === "building"
            ? Loader2
            : Clock;
  return (
    <span className="inline-flex items-center gap-1.5 text-body text-ink">
      <Icon
        aria-hidden="true"
        className={
          status === "ready"
            ? "size-4 text-success"
            : status === "failed"
              ? "size-4 text-danger"
              : status === "building"
                ? "size-4 animate-spin text-ink-muted"
                : "size-4 text-ink-muted"
        }
      />
      {deploymentStatusText(status)}
    </span>
  );
}

/** A word badge (`Production`, `Previous`, `Closed`): text on a subtle background, never colour alone. */
export function WordBadge({
  children,
  tone = "neutral",
}: {
  children: ReactNode;
  tone?: "neutral" | "success";
}) {
  return (
    <span
      className={cn(
        "rounded-sm px-1.5 py-0.5 text-caption font-medium text-ink",
        tone === "success" ? "bg-success-subtle" : "bg-surface-subtle",
      )}
    >
      {children}
    </span>
  );
}

/** The viewer's note above a tab (AC-18). */
export function ReadOnlyNote({ text }: { text: string }) {
  return (
    <p className="rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink">
      {text}
    </p>
  );
}

/** A polite status line that reports a change (AC-18). Empty, it takes no room. */
export function StatusLine({ text }: { text: string }) {
  return (
    <p role="status" className="text-small text-ink empty:hidden">
      {text}
    </p>
  );
}
