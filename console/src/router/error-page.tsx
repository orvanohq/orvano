import { isRouteErrorResponse, useRouteError } from "react-router";

import { feedbackUrl } from "@/feedback/feedback";

import { basePath } from "./navigation";

/**
 * A failed dynamic import: an open tab after an upgrade asks for a chunk the new build no longer has. Chromium,
 * Firefox and Safari word it differently.
 */
function isStaleChunk(error: unknown): boolean {
  const message = error instanceof Error ? error.message : String(error);
  return /dynamically imported module|Importing a module script failed|error loading dynamically imported module/i.test(
    message,
  );
}

const linkClass =
  "rounded-sm font-medium text-brand underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring";
const buttonClass =
  "inline-flex h-9 items-center justify-center rounded-md bg-primary px-4 text-body font-medium text-primary-foreground outline-none hover:bg-primary/90 focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2";

/**
 * The root route's error boundary (spec 0074, "Files and folders"). It renders outside the providers and the router's
 * frames, so it draws its own card in the entry style with plain elements: a stale chunk asks for a reload, anything
 * else says something went wrong.
 */
export function ErrorPage() {
  const error = useRouteError();
  const stale = isStaleChunk(error);
  const title = stale ? "The console was updated" : "Something went wrong";
  if (!stale && !isRouteErrorResponse(error)) {
    console.error(error);
  }

  return (
    <div className="flex min-h-svh flex-col items-center justify-center bg-surface-subtle px-4 py-10">
      <main
        id="main"
        tabIndex={-1}
        className="flex w-full max-w-[400px] flex-col gap-5 rounded-lg border border-border bg-surface p-6 shadow-popover outline-none"
      >
        <div className="flex flex-col gap-1.5">
          <h1 tabIndex={-1} className="text-h1 text-ink outline-none">
            {title}
          </h1>
          <p className="text-body text-ink-muted">
            {stale
              ? "Reload to get the new version."
              : "The console hit an error it could not recover from. Reload the page to try again."}
          </p>
        </div>
        <div className="flex flex-wrap items-center gap-4">
          <button
            type="button"
            className={buttonClass}
            onClick={() => window.location.reload()}
          >
            Reload
          </button>
          {!stale && (
            <>
              <a href={`${basePath}/`} className={linkClass}>
                Go to your projects
              </a>
              <a
                href={feedbackUrl}
                target="_blank"
                rel="noreferrer"
                className={linkClass}
              >
                Report a problem
                <span className="sr-only"> (opens in a new tab)</span>
              </a>
            </>
          )}
        </div>
      </main>
    </div>
  );
}
