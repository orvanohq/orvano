"use client";

import { useQueryClient } from "@tanstack/react-query";
import { useRef, useState } from "react";

import type { EmailTopic, TopicSubscriber } from "@orvano/management";

import { Button } from "@/components/ui/button";
import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";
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
import { LoadFailed, MembersLoading } from "@/members/members-table";

import { formatTime } from "./sends";
import {
  changedByLabels,
  removeSubscriber,
  stateLabels,
  subscribersKey,
  topicsKey,
  useSubscribersQuery,
} from "./topics";

/**
 * A topic's subscribers (spec 0054, AC-9, AC-27): every row with the user's current email, its state, who made the
 * last change and when. A developer or admin removes a subscribed user; an opt out stays, since only the user can
 * undo it, and the console never adds anyone.
 */
export function SubscribersSheet({
  project,
  topic,
  canChange,
  onClose,
  onCloseAutoFocus,
}: {
  project: string;
  topic: EmailTopic | null;
  canChange: boolean;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  return (
    <Sheet open={topic !== null} onOpenChange={(next) => !next && onClose()}>
      <SheetContent
        side="right"
        className="w-full sm:max-w-2xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle>
            {topic ? `Subscribers of ${topic.name}` : "Subscribers"}
          </SheetTitle>
          <SheetDescription>
            Users on this topic, and those who opted out of it. Only a user can
            undo their own opt out.
          </SheetDescription>
        </SheetHeader>
        {topic && (
          <Subscribers
            key={topic.key}
            project={project}
            topic={topic.key}
            canChange={canChange}
          />
        )}
      </SheetContent>
    </Sheet>
  );
}

function Subscribers({
  project,
  topic,
  canChange,
}: {
  project: string;
  topic: string;
  canChange: boolean;
}) {
  const client = useQueryClient();
  const query = useSubscribersQuery(project, topic);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const [done, setDone] = useState("");
  const [busy, setBusy] = useState<string | null>(null);
  const list = useRef<HTMLDivElement>(null);
  const rows = query.data?.pages.flatMap((page) => page.data) ?? [];

  const remove = async (row: TopicSubscriber) => {
    setProblem(null);
    setDone("");
    setBusy(row.user_id);
    try {
      await removeSubscriber(project, topic, row.user_id);
      await Promise.all([
        client.invalidateQueries({
          queryKey: subscribersKey(project, topic),
        }),
        client.invalidateQueries({ queryKey: topicsKey(project) }),
      ]);
      setDone(`Removed ${row.email ?? row.user_id} from this topic.`);
      // The row is gone with its button: keep focus in the sheet, on the list.
      list.current?.focus();
    } catch (error) {
      setProblem(problemOf(error));
    } finally {
      setBusy(null);
    }
  };

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-3 overflow-auto px-4 pb-4">
      <ActionAlert problem={problem} />
      <p role="status" className="text-small text-ink empty:sr-only">
        {done}
      </p>
      {query.isPending ? (
        <MembersLoading label="Loading subscribers" />
      ) : query.isError ? (
        <LoadFailed error={query.error} retry={() => void query.refetch()} />
      ) : rows.length === 0 ? (
        <p className="text-body text-ink-muted">No one is on this topic yet.</p>
      ) : (
        <div
          ref={list}
          tabIndex={-1}
          className="flex flex-col gap-3 outline-none"
        >
          <TableScroll label="Subscribers">
            <Table>
              <caption className="sr-only">Subscribers of this topic</caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">User</TableHead>
                  <TableHead scope="col">State</TableHead>
                  <TableHead scope="col">Changed by</TableHead>
                  <TableHead scope="col">Changed</TableHead>
                  {canChange && (
                    <TableHead scope="col">
                      <span className="sr-only">Actions</span>
                    </TableHead>
                  )}
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((row) => (
                  <TableRow key={row.user_id}>
                    <TableCell className="break-all">
                      {row.email ?? (
                        <span className="text-ink-muted">No email</span>
                      )}
                      <span className="block font-mono text-mono-small text-ink-muted">
                        {row.user_id}
                      </span>
                    </TableCell>
                    <TableCell className="whitespace-nowrap">
                      {stateLabels[row.state] ?? row.state}
                    </TableCell>
                    <TableCell>
                      {changedByLabels[row.changed_by] ?? row.changed_by}
                    </TableCell>
                    <TableCell className="whitespace-nowrap text-ink-muted">
                      <time dateTime={row.updated_at}>
                        {formatTime(row.updated_at)}
                      </time>
                    </TableCell>
                    {canChange && (
                      <TableCell className="text-right">
                        {row.state === "subscribed" && (
                          <Button
                            variant="secondary"
                            size="sm"
                            disabled={busy !== null}
                            aria-label={`Remove ${row.email ?? row.user_id}`}
                            onClick={() => void remove(row)}
                          >
                            Remove
                          </Button>
                        )}
                      </TableCell>
                    )}
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {query.hasNextPage && (
            <div>
              <Button
                variant="secondary"
                disabled={query.isFetchingNextPage}
                onClick={() => void query.fetchNextPage()}
              >
                Load more
              </Button>
            </div>
          )}
        </div>
      )}
    </div>
  );
}
