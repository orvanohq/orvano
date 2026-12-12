"use client";

import { cn } from "cn";

import { useLocalDev } from "@/auth/session";
import { Badge } from "@/components/ui/badge";

/** Mailpit's inbox on a local dev stack, beside the console on the same origin (spec 0059). Outside `/console`. */
export const localDevInbox = "/mail/";

/**
 * The "Local dev" badge and the inbox link, shown only when `GET /v1/setup` says `local_dev` (`orvano dev`, spec 0059,
 * AC-10): in the top bar and on the entry screens. The word says it, so it never rests on colour alone.
 */
export function LocalDevBadge({ className }: { className?: string }) {
  const localDev = useLocalDev();
  if (!localDev) {
    return null;
  }
  return (
    <span className={cn("flex shrink-0 items-center gap-2", className)}>
      <Badge variant="warning" dot>
        Local dev
      </Badge>
      {/* A plain link: the inbox is not a console page, so Next's basePath must not touch it. */}
      <a
        href={localDevInbox}
        className="rounded-sm text-small text-ink-muted underline-offset-4 outline-none hover:text-ink hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:ring-offset-background"
      >
        Inbox<span className="sr-only"> (local mail)</span>
      </a>
    </span>
  );
}
