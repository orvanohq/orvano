import { createContext, useContext, type ReactNode, type Ref } from "react";

import { Page } from "@/components/page";
import { PageHeader } from "@/components/page-header";

/**
 * True inside the project Settings frame, where each section is a page of its own (spec 0074, AC-23). Everywhere else a
 * `SettingsSection` stays a section of the page it sits on.
 */
export const SectionIsPageContext = createContext(false);

/**
 * One settings section: an `h2`, a line on what it holds, and its content in a bordered panel. On a project Settings
 * page it is the page itself: the title becomes the page `h1` (through `PageHeader`) above the bordered content.
 */
export function SettingsSection({
  id,
  title,
  description,
  actions,
  children,
  sectionRef,
}: {
  /** Makes the section itself focusable (`tabIndex={-1}`) and hands it over, for a move that lands on it. */
  sectionRef?: Ref<HTMLElement>;
  id: string;
  title: string;
  description: ReactNode;
  actions?: ReactNode;
  children: ReactNode;
}) {
  const isPage = useContext(SectionIsPageContext);
  if (isPage) {
    return (
      <Page width="form">
        <section aria-labelledby={id} className="flex flex-col gap-6">
          <PageHeader
            titleId={id}
            title={title}
            description={description}
            actions={actions}
          />
          <div className="flex flex-col gap-4 rounded-lg border border-border bg-surface p-4 sm:p-6">
            {children}
          </div>
        </section>
      </Page>
    );
  }
  return (
    <section
      ref={sectionRef}
      tabIndex={sectionRef ? -1 : undefined}
      aria-labelledby={id}
      className="flex flex-col gap-4 rounded-lg border border-border bg-surface p-4 outline-none focus-visible:ring-2 focus-visible:ring-ring sm:p-6"
    >
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="flex min-w-0 flex-col gap-1">
          <h2 id={id} className="text-h2 text-ink">
            {title}
          </h2>
          <p className="text-body text-ink-muted">{description}</p>
        </div>
        {actions && <div className="flex shrink-0 gap-2">{actions}</div>}
      </div>
      {children}
    </section>
  );
}
