import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { announce } from "@/palette/store";
import { TypeToConfirm } from "@/components/type-to-confirm";
import { Megaphone } from "lucide-react";
import { EmptyState } from "@/components/states/empty-state";
import { ReadOnlyNote } from "@/components/read-only-note";
import { LoadMore } from "@/components/load-more";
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
import { LoadError } from "@/components/states/load-error";
import { loadFailed } from "@/components/states/load-failed";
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
  const [deleting, setDeleting] = useState(false);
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
    setDeleting(true);
    try {
      await deleteTopic(project, topic.key);
      await client.invalidateQueries({ queryKey: topicsKey(project) });
      setRemoving(null);
      announce(`The ${topic.key} topic is deleted.`);
    } catch (error) {
      setProblem(problemOf(error));
    } finally {
      setDeleting(false);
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
        <ReadOnlyNote text="Developers and admins can create, change and delete topics." />
      )}
      {topics.isPending ? (
        <TableSkeleton label="Loading topics" />
      ) : loadFailed(topics) ? (
        <LoadError error={topics.error} retry={() => void topics.refetch()} />
      ) : rows.length === 0 ? (
        <EmptyState icon={Megaphone} title="No topics yet">
          {canChange
            ? "Create a topic, then your app subscribes users to it."
            : "This project has no topics."}
        </EmptyState>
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
                  <TableHead scope="col" className="text-right">
                    Subscribers
                  </TableHead>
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
                    <TableCell className="text-right tabular-nums">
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
          <LoadMore query={topics} />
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
          <Dialog
            open={removing !== null}
            onOpenChange={(open) => {
              if (!open && !deleting) {
                setRemoving(null);
                setProblem(null);
              }
            }}
          >
            <DialogContent onCloseAutoFocus={returnFocus}>
              <DialogHeader>
                <DialogTitle>
                  Delete the {removing?.key ?? ""} topic?
                </DialogTitle>
                <DialogDescription>
                  The topic and every subscription to it are deleted, opt outs
                  included, so a new {removing?.key ?? ""} topic starts with no
                  one on it. Its emails still queued are skipped.
                </DialogDescription>
              </DialogHeader>
              <TypeToConfirm
                resourceName={removing?.key ?? ""}
                actionLabel={deleting ? "Deleting…" : "Delete topic"}
                disabled={deleting}
                onConfirm={() => removing && void remove(removing)}
              >
                <ActionAlert problem={problem} />
              </TypeToConfirm>
            </DialogContent>
          </Dialog>
        </>
      )}
    </SettingsSection>
  );
}
