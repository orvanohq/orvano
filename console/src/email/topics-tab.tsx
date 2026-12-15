import { useQueryClient } from "@tanstack/react-query";
import { Pencil, Plus, Trash2, Users } from "lucide-react";
import { useId, useRef, useState } from "react";

import type { EmailTopic } from "@orvano/management";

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
import {
  ActionAlert,
  problemOf,
  type ActionProblem,
} from "@/members/action-alert";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";
import { usePaletteAction } from "@/palette/intent";

import { SubscribersSheet } from "./subscribers-sheet";
import { TopicDialog } from "./topic-dialog";
import { deleteTopic, topicsKey, useTopicsQuery } from "./topics";

/**
 * Email, Topics (spec 0054, AC-27): the project's topics with their key, name, whether users join them themselves
 * and how many are subscribed; New, Edit and a confirmed Delete for developers and admins, and every topic's
 * subscribers for everyone.
 */
export function TopicsTab({ project }: { project: string }) {
  const id = useId();
  const canChange = hasRole(useRole(), "developer");
  const topics = useTopicsQuery(project);
  const client = useQueryClient();
  const newButton = useRef<HTMLButtonElement>(null);
  // The control that opened a dialog or the sheet, to give focus back to when it closes (WCAG 2.4.3).
  const opener = useRef<HTMLElement | null>(null);
  const [dialog, setDialog] = useState<{
    open: boolean;
    editing: EmailTopic | null;
  }>({ open: false, editing: null });
  const [removing, setRemoving] = useState<EmailTopic | null>(null);
  const [viewing, setViewing] = useState<EmailTopic | null>(null);
  const [problem, setProblem] = useState<ActionProblem | null>(null);

  const returnFocus = (event: Event) => {
    event.preventDefault();
    const target = opener.current;
    opener.current = null;
    if (target && target.isConnected) {
      target.focus();
    } else {
      newButton.current?.focus();
    }
  };

  const newTopic = () => {
    opener.current = newButton.current;
    setDialog({ open: true, editing: null });
  };
  // The command palette's New email topic runs the button's own function (spec 0088).
  usePaletteAction("email.new_topic", newTopic, { enabled: canChange });

  const remove = async (topic: EmailTopic) => {
    setProblem(null);
    try {
      await deleteTopic(project, topic.key);
      await client.invalidateQueries({ queryKey: topicsKey(project) });
    } catch (error) {
      setProblem(problemOf(error));
    }
  };

  const rows = topics.data?.pages.flatMap((page) => page.data) ?? [];
  return (
    <SettingsSection
      id={`${id}-title`}
      title="Topics"
      description="Lists of users your app emails, such as news. Users subscribe and unsubscribe from your app, and every topic email carries an unsubscribe link."
      actions={
        canChange && (
          <Button ref={newButton} variant="secondary" onClick={newTopic}>
            <Plus aria-hidden="true" />
            New topic
          </Button>
        )
      }
    >
      {!canChange && (
        <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
          Developers and admins can create, change and delete topics.
        </p>
      )}
      <ActionAlert problem={problem} />
      {topics.isPending ? (
        <TableSkeleton label="Loading topics" />
      ) : topics.isError ? (
        <LoadError error={topics.error} retry={() => void topics.refetch()} />
      ) : rows.length === 0 ? (
        <p className="text-body text-ink-muted">No topics yet.</p>
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="Topics">
            <Table>
              <caption className="sr-only">
                Email topics of this project
              </caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Key</TableHead>
                  <TableHead scope="col">Name</TableHead>
                  <TableHead scope="col">Self service</TableHead>
                  <TableHead scope="col">Subscribers</TableHead>
                  <TableHead scope="col">
                    <span className="sr-only">Actions</span>
                  </TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((topic) => (
                  <TableRow key={topic.key}>
                    <TableCell className="font-mono text-mono-small font-medium text-ink">
                      {topic.key}
                    </TableCell>
                    <TableCell>
                      <span className="text-ink">{topic.name}</span>
                      {topic.description && (
                        <span className="block max-w-80 truncate text-small text-ink-muted">
                          {topic.description}
                        </span>
                      )}
                    </TableCell>
                    <TableCell>{topic.self_service ? "Yes" : "No"}</TableCell>
                    <TableCell className="tabular-nums">
                      {topic.subscriber_count.toLocaleString("en-US")}
                    </TableCell>
                    <TableCell>
                      <span className="flex justify-end gap-1">
                        <Button
                          variant="ghost"
                          size="sm"
                          aria-label={`Subscribers of ${topic.key}`}
                          onClick={(event) => {
                            opener.current = event.currentTarget;
                            setViewing(topic);
                          }}
                        >
                          <Users aria-hidden="true" />
                          Subscribers
                        </Button>
                        {canChange && (
                          <>
                            <Button
                              variant="ghost"
                              size="icon-sm"
                              aria-label={`Edit ${topic.key}`}
                              onClick={(event) => {
                                opener.current = event.currentTarget;
                                setDialog({ open: true, editing: topic });
                              }}
                            >
                              <Pencil aria-hidden="true" />
                            </Button>
                            <Button
                              variant="ghost"
                              size="icon-sm"
                              aria-label={`Delete ${topic.key}`}
                              onClick={(event) => {
                                opener.current = event.currentTarget;
                                setRemoving(topic);
                              }}
                            >
                              <Trash2 aria-hidden="true" />
                            </Button>
                          </>
                        )}
                      </span>
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {topics.hasNextPage && (
            <div>
              <Button
                variant="secondary"
                disabled={topics.isFetchingNextPage}
                onClick={() => void topics.fetchNextPage()}
              >
                Load more
              </Button>
            </div>
          )}
        </div>
      )}
      <SubscribersSheet
        project={project}
        topic={viewing}
        canChange={canChange}
        onClose={() => setViewing(null)}
        onCloseAutoFocus={returnFocus}
      />
      {canChange && (
        <>
          <TopicDialog
            key={dialog.editing?.key ?? "new"}
            project={project}
            open={dialog.open}
            editing={dialog.editing}
            onOpenChange={(open) => setDialog((d) => ({ ...d, open }))}
            onCloseAutoFocus={returnFocus}
          />
          <ConfirmDialog
            open={removing !== null}
            onOpenChange={(open) => !open && setRemoving(null)}
            onCloseAutoFocus={returnFocus}
            title={`Delete the ${removing?.key ?? ""} topic?`}
            description={`The topic and every subscription to it are deleted, opt outs included, so a new ${removing?.key ?? ""} topic starts with no one on it. Its emails still queued are skipped.`}
            action="Delete topic"
            destructive
            onConfirm={async () => {
              if (removing) {
                await remove(removing);
              }
            }}
          />
        </>
      )}
    </SettingsSection>
  );
}
