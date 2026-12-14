import type { ReactNode } from "react";

import { LocalDevBadge } from "@/shell/local-dev-badge";
import { ThemeMenu } from "@/shell/theme-menu";

/** The first run guide on the docs site: the setup token, signing in, sessions and a lost password. */
export const firstRunDocs = "https://orvano.dev/docs/start/first-run/";
/** How console passwords are reset, by email or on the server (spec 0024). */
export const accountEmailsDocs =
  "https://orvano.dev/docs/start/account-emails/";

/**
 * The page around the setup and sign in screens and the session gate's own states (spec 0010, "Entry screens"):
 * no rail and no drawer, the Orvano mark, the "Local dev" badge on a local dev instance (spec 0059) and the theme menu
 * on top, one centered column about 400px wide, and a
 * quiet footer. Owns `main#main`, the skip link's target.
 */
export function EntryFrame({ children }: { children: ReactNode }) {
  return (
    <div className="flex min-h-svh flex-col bg-surface-subtle">
      <header className="flex h-12 shrink-0 items-center gap-2 px-4">
        <span aria-hidden="true" className="size-2.5 rounded-sm bg-brand" />
        <span className="text-body font-semibold text-ink">Orvano</span>
        <div className="ml-auto flex items-center gap-3">
          <LocalDevBadge />
          <ThemeMenu />
        </div>
      </header>
      <main
        id="main"
        tabIndex={-1}
        className="flex flex-1 flex-col items-center justify-center px-4 py-10 outline-none"
      >
        <div className="flex w-full max-w-[400px] flex-col gap-6">
          {children}
        </div>
      </main>
      <footer className="flex shrink-0 flex-wrap items-center justify-center gap-x-4 gap-y-1 px-4 pb-6 text-small text-ink-muted">
        <span>Orvano, your own backend</span>
        <span aria-hidden="true">·</span>
        <a
          href={firstRunDocs}
          className="rounded-sm underline-offset-4 outline-none hover:text-ink hover:underline focus-visible:ring-2 focus-visible:ring-ring"
        >
          First run guide
        </a>
      </footer>
    </div>
  );
}

/** The raised card in the middle of an entry page: a heading, a short line, then its content. */
export function EntryCard({
  title,
  description,
  children,
  headingId,
}: {
  title: string;
  description: ReactNode;
  children: ReactNode;
  headingId?: string;
}) {
  return (
    <section
      aria-labelledby={headingId}
      className="flex flex-col gap-5 rounded-lg border border-border bg-surface p-6 shadow-popover"
    >
      <div className="flex flex-col gap-1.5">
        <h1
          tabIndex={-1}
          id={headingId}
          className="text-h1 text-ink outline-none"
        >
          {title}
        </h1>
        <div className="text-body text-ink-muted">{description}</div>
      </div>
      {children}
    </section>
  );
}

/**
 * Shown instead of a form on a page that is not a secure context (plain HTTP to a host other than localhost): the
 * session cookie is `Secure`, so the browser would drop it and sign in could never work.
 */
export function HttpsNotice() {
  return (
    <div
      role="note"
      className="flex flex-col gap-2 rounded-md border border-warning bg-warning-subtle p-4 text-body text-ink"
    >
      <p className="font-semibold">This page needs HTTPS</p>
      <p>
        The console signs you in with a secure cookie, which browsers only keep
        over HTTPS or on localhost. Open Orvano at its HTTPS address, or on
        localhost.
      </p>
      <a
        href={firstRunDocs}
        className="w-fit rounded-sm font-medium text-brand-ink underline underline-offset-4 outline-none focus-visible:ring-2 focus-visible:ring-ring"
      >
        Why the console needs HTTPS
      </a>
    </div>
  );
}
