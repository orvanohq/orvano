import { Page } from "@/components/page";
import { Link } from "@/router/navigation";
import { notFoundTitle } from "@/shell/nav";

/**
 * Every address that is no page (spec 0003, "Not found"; spec 0074): the router's `*` route draws it in the console
 * frame with no navigation, and the host answers such a path `404` with `404.html`, which loads the same app.
 */
export function NotFoundPage() {
  return (
    <Page width="form" className="gap-2 py-12">
      <h1 tabIndex={-1} className="text-h1 text-ink outline-none">
        {notFoundTitle}
      </h1>
      <p className="text-body text-ink-muted">
        Check the address, or go back to{" "}
        <Link
          href="/"
          className="rounded-sm font-medium text-brand underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring"
        >
          your projects
        </Link>
        .
      </p>
    </Page>
  );
}
