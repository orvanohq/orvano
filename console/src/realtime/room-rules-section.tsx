import { useQueryClient } from "@tanstack/react-query";
import { Pencil, Plus, Trash2 } from "lucide-react";
import { useId, useRef, useState } from "react";
import type { RoomRule } from "@orvano/management";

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

import { RoomRuleDialog } from "./room-rule-dialog";
import {
  deleteRoomRule,
  principalsText,
  roomRulesKey,
  useRoomRulesQuery,
} from "./room-rules";

function Principals({ list }: { list: readonly string[] }) {
  return list.length === 0 ? (
    <span className="text-ink-muted">Nobody</span>
  ) : (
    <span className="font-mono text-mono-small text-ink">
      {principalsText(list)}
    </span>
  );
}

/**
 * Room rules (spec 0044, AC-16): who may join and who may send in the presence and broadcast rooms under each prefix.
 * A developer or admin adds, edits and deletes rules; a viewer reads them.
 */
export function RoomRulesSection({ project }: { project: string }) {
  const id = useId();
  const canChange = hasRole(useRole(), "developer");
  const rules = useRoomRulesQuery(project);
  const client = useQueryClient();
  const addButton = useRef<HTMLButtonElement>(null);
  const [dialog, setDialog] = useState<{
    open: boolean;
    editing: RoomRule | null;
  }>({ open: false, editing: null });
  const [removing, setRemoving] = useState<RoomRule | null>(null);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  // The command palette's Add room rule opens the same dialog (spec 0088).
  usePaletteAction(
    "realtime.add_rule",
    () => setDialog({ open: true, editing: null }),
    { enabled: canChange },
  );

  const remove = async (rule: RoomRule) => {
    setProblem(null);
    try {
      await deleteRoomRule(project, rule.prefix);
      await client.invalidateQueries({ queryKey: roomRulesKey(project) });
    } catch (error) {
      setProblem(problemOf(error));
    }
  };

  const rows = rules.data?.pages.flatMap((page) => page.data) ?? [];
  return (
    <SettingsSection
      id={`${id}-title`}
      title="Room rules"
      description="Who may join a presence or broadcast room, and who may track presence or send in it. The rule with the longest prefix that matches the room wins."
      actions={
        canChange && (
          <Button
            ref={addButton}
            variant="secondary"
            onClick={() => setDialog({ open: true, editing: null })}
          >
            <Plus aria-hidden="true" />
            Add rule
          </Button>
        )
      }
    >
      <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
        Rooms no rule matches: signed in users may join and send. A{" "}
        <span className="font-mono">*</span> rule changes that for every room.
        {!canChange && " Developers and admins can change these rules."}
      </p>
      <ActionAlert problem={problem} />
      {rules.isPending ? (
        <TableSkeleton label="Loading room rules" />
      ) : rules.isError ? (
        <LoadError error={rules.error} retry={() => void rules.refetch()} />
      ) : rows.length === 0 ? (
        <p className="text-body text-ink-muted">No room rules yet.</p>
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="Room rules">
            <Table>
              <caption className="sr-only">Room rules of this project</caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Prefix</TableHead>
                  <TableHead scope="col">Who may join</TableHead>
                  <TableHead scope="col">Who may send</TableHead>
                  {canChange && (
                    <TableHead scope="col">
                      <span className="sr-only">Actions</span>
                    </TableHead>
                  )}
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((rule) => (
                  <TableRow key={rule.prefix}>
                    <TableCell className="font-mono text-mono-small font-medium text-ink">
                      {rule.prefix}
                    </TableCell>
                    <TableCell>
                      <Principals list={rule.join} />
                    </TableCell>
                    <TableCell>
                      <Principals list={rule.send} />
                    </TableCell>
                    {canChange && (
                      <TableCell>
                        <span className="flex justify-end gap-1">
                          <Button
                            variant="ghost"
                            size="icon-sm"
                            aria-label={`Edit ${rule.prefix}`}
                            onClick={() =>
                              setDialog({ open: true, editing: rule })
                            }
                          >
                            <Pencil aria-hidden="true" />
                          </Button>
                          <Button
                            variant="ghost"
                            size="icon-sm"
                            aria-label={`Delete ${rule.prefix}`}
                            onClick={() => setRemoving(rule)}
                          >
                            <Trash2 aria-hidden="true" />
                          </Button>
                        </span>
                      </TableCell>
                    )}
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {rules.hasNextPage && (
            <div>
              <Button
                variant="secondary"
                disabled={rules.isFetchingNextPage}
                onClick={() => void rules.fetchNextPage()}
              >
                Load more
              </Button>
            </div>
          )}
        </div>
      )}
      {canChange && (
        <>
          <RoomRuleDialog
            key={dialog.editing?.prefix ?? "new"}
            project={project}
            open={dialog.open}
            editing={dialog.editing}
            onOpenChange={(open) => setDialog((d) => ({ ...d, open }))}
          />
          <ConfirmDialog
            open={removing !== null}
            onOpenChange={(open) => !open && setRemoving(null)}
            onCloseAutoFocus={(event) => {
              event.preventDefault();
              addButton.current?.focus();
            }}
            title={`Delete the ${removing?.prefix ?? ""} rule?`}
            description="Its rooms fall back to the next shorter prefix, or to signed in users. Live subscriptions that lose a room end at once."
            action="Delete rule"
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
