import { EmptyState } from "@/components/states/empty-state";
import { PageHeader } from "@/components/page-header";
import { Redirect } from "@/router/navigation";
import { pages } from "@/router/pages";

import type { NavItem } from "./nav";
import { useGuardedProjectId } from "./project-guard";
import { projectHref } from "./project-id";
import { Page } from "@/components/page";

/** What a placeholder destination shows on the dev server until its feature builds the real page (spec 0003, AC-10). */
export function StubPage({ item }: { item: NavItem }) {
  return (
    <Page width="form">
      <PageHeader title={item.title} description={item.description} />
      <EmptyState icon={item.icon} title={`${item.title} isn't built yet`}>
        This page arrives in milestone {item.milestone}.
      </EmptyState>
    </Page>
  );
}

/**
 * A placeholder's address in a release build (spec 0074, AC-19): the same project's Database page, with no history
 * entry. It renders inside the project guard, so a missing or malformed project goes to Projects first.
 */
export function StubRedirect() {
  return (
    <Redirect href={projectHref(pages.database.path, useGuardedProjectId())} />
  );
}

/** The page for a placeholder: itself on the dev server, the redirect in a release build. */
export function stubFor(item: NavItem) {
  return function Placeholder() {
    return import.meta.env.DEV ? <StubPage item={item} /> : <StubRedirect />;
  };
}
