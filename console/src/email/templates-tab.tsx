import { FileText } from "lucide-react";
import { EmptyState } from "@/components/states/empty-state";
import { ReadOnlyNote } from "@/components/read-only-note";
import { LoadMore } from "@/components/load-more";
import { Plus } from "lucide-react";
import { Link } from "@/router/navigation";
import { useId, useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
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
import { LoadError } from "@/components/states/load-error";
import { loadFailed } from "@/components/states/load-failed";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";

import { TemplateDialog, templateHref } from "./template-dialog";
import { useEmailTemplatesQuery } from "./templates";
import { When } from "@/components/when";
import { usePaletteAction } from "@/palette/intent";

/**
 * Email, Templates (spec 0056, AC-20): the project's templates with their key, name, subject, variables and when they
 * last changed, each key opening its editor; "New template" for developers and admins.
 */
export function TemplatesTab({ project }: { project: string }) {
  const id = useId();
  const canChange = hasRole(useRole(), "developer");
  const templates = useEmailTemplatesQuery(project);
  const newButton = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  const rows = templates.data?.pages.flatMap((page) => page.data) ?? [];
  // The command palette's New email template opens the same dialog (spec 0088).
  usePaletteAction("email.new_template", () => setOpen(true), {
    enabled: canChange,
  });

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Templates"
      description="Emails your app sends by key, with variables of your own. A send copies the template when it is made, so a change reaches only later sends."
      actions={
        canChange && (
          <Button
            ref={newButton}
            variant="secondary"
            onClick={() => setOpen(true)}
          >
            <Plus aria-hidden="true" />
            New template
          </Button>
        )
      }
    >
      {!canChange && (
        <ReadOnlyNote text="Developers and admins can create, change and delete templates." />
      )}
      {templates.isPending ? (
        <TableSkeleton label="Loading templates" />
      ) : loadFailed(templates) ? (
        <LoadError
          error={templates.error}
          retry={() => void templates.refetch()}
        />
      ) : rows.length === 0 ? (
        <EmptyState icon={FileText} title="No templates yet">
          {canChange
            ? "A template keeps an email's subject and text, with variables you fill in when you send it."
            : "This project has no email templates."}
        </EmptyState>
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="Templates">
            <Table>
              <caption className="sr-only">
                Email templates of this project
              </caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Key</TableHead>
                  <TableHead scope="col">Name</TableHead>
                  <TableHead scope="col">Subject</TableHead>
                  <TableHead scope="col">Variables</TableHead>
                  <TableHead scope="col">Updated</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((template) => (
                  <TableRow key={template.key}>
                    <TableCell>
                      <Link
                        href={templateHref(project, template.key)}
                        className="rounded-sm font-mono text-mono-small font-medium text-brand-ink underline outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
                      >
                        {template.key}
                      </Link>
                    </TableCell>
                    <TableCell>
                      <span className="text-ink">{template.name}</span>
                      {template.description && (
                        <span className="block max-w-80 truncate text-small text-ink-muted">
                          {template.description}
                        </span>
                      )}
                    </TableCell>
                    <TableCell
                      className="max-w-64 truncate"
                      title={template.subject}
                    >
                      {template.subject}
                    </TableCell>
                    <TableCell>
                      {template.variables.length === 0 &&
                      !template.topic_only ? (
                        <span className="text-ink-muted">None</span>
                      ) : (
                        <ul className="flex flex-wrap gap-1">
                          {template.variables.map((name) => (
                            <li
                              key={name}
                              className="rounded-sm bg-surface-subtle px-1.5 py-0.5 font-mono text-mono-small text-ink"
                            >
                              {name}
                            </li>
                          ))}
                          {template.topic_only && (
                            <li className="text-small text-ink-muted">
                              Topic sends only
                            </li>
                          )}
                        </ul>
                      )}
                    </TableCell>
                    <TableCell className="whitespace-nowrap text-ink-muted">
                      <When value={template.updated_at} />
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          <LoadMore query={templates} />
        </div>
      )}
      {canChange && (
        <TemplateDialog
          project={project}
          open={open}
          onOpenChange={setOpen}
          onCloseAutoFocus={(event) => {
            // After a create the editor opens; only a cancel gives focus back.
            if (newButton.current?.isConnected) {
              event.preventDefault();
              newButton.current.focus();
            }
          }}
        />
      )}
    </SettingsSection>
  );
}
