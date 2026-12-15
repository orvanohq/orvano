import { KeyRound, Plus } from "lucide-react";
import { useQueryClient } from "@tanstack/react-query";
import { useRef, useState } from "react";
import { OrvanoApiError } from "orvano";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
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
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { useGuardedProjectId } from "@/shell/project-guard";

import { ReadOnlyNote } from "../function-page";
import { loaded } from "../functions";
import { ProblemAlert } from "../problem-alert";
import { SecretDialog } from "./secret-dialog";
import { deleteSecret, secretsKey, useSecretsQuery } from "./secrets";
import { When } from "@/components/when";
import { usePaletteAction } from "@/palette/intent";

/**
 * The Secrets page (spec 0068, AC-15): the project's secret names with their dates, Add secret, Change value and
 * Delete for developers and admins. Values are never shown.
 */
export function SecretsPage() {
  const project = useGuardedProjectId();
  const client = useQueryClient();
  const secrets = useSecretsQuery(project);
  const canChange = hasRole(useRole(), "developer");
  const list = loaded(secrets.data?.pages);
  const [editing, setEditing] = useState<{ name: string | null } | null>(null);
  const [removing, setRemoving] = useState<string | null>(null);
  const [status, setStatus] = useState("");
  const [error, setError] = useState<unknown>(null);
  const opener = useRef<HTMLElement | null>(null);
  const addButton = useRef<HTMLButtonElement>(null);
  const heading = useRef<HTMLHeadingElement>(null);

  const open = (name: string | null, from: HTMLElement) => {
    opener.current = from;
    setStatus("");
    setError(null);
    setEditing({ name });
  };

  // The command palette's Add secret runs the button's own function (spec 0088).
  usePaletteAction(
    "functions.add_secret",
    () => {
      const from = addButton.current ?? heading.current;
      if (from) {
        open(null, from);
      }
    },
    { enabled: canChange },
  );

  const remove = async (name: string) => {
    setError(null);
    try {
      await deleteSecret(project, name);
      setStatus(`The secret ${name} was deleted.`);
    } catch (failure) {
      if (!(
        failure instanceof OrvanoApiError && failure.code === "secret.not_found"
      )) {
        setError(failure);
        return;
      }
      setStatus(`The secret ${name} was deleted.`);
    }
    await client.invalidateQueries({ queryKey: secretsKey(project) });
  };

  return (
    <div className="flex flex-col gap-4">
      <header className="flex flex-wrap items-end gap-3">
        <div className="flex min-w-0 flex-1 flex-col">
          <p className="text-caption font-medium text-ink-muted">Functions</p>
          <h1
            ref={heading}
            tabIndex={-1}
            className="text-h1 font-medium text-ink outline-none"
          >
            Secrets
          </h1>
          <p className="max-w-prose text-body text-ink-muted">
            Every function of this project gets every secret as an environment
            variable. Values are sealed when you save them and are never shown
            again.
          </p>
        </div>
        {canChange && (
          <Button
            ref={addButton}
            onClick={(event) => open(null, event.currentTarget)}
          >
            <Plus aria-hidden="true" data-icon="inline-start" />
            Add secret
          </Button>
        )}
      </header>
      {!canChange && (
        <ReadOnlyNote text="You can see the secret names. Developers and admins add, change and delete secrets." />
      )}
      <p role="status" className="text-small text-ink empty:hidden">
        {status}
      </p>
      <ProblemAlert error={error} />
      {secrets.isPending ? (
        <TableSkeleton label="Loading the secrets" />
      ) : secrets.isError ? (
        <LoadError error={secrets.error} retry={() => void secrets.refetch()} />
      ) : list.length === 0 ? (
        <EmptyState icon={KeyRound} title="No secrets yet">
          Keep API keys and passwords out of your code: add them here and read
          them from the environment in your function.
        </EmptyState>
      ) : (
        <>
          <TableScroll label="Secrets">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Name</TableHead>
                  <TableHead>Created</TableHead>
                  <TableHead>Updated</TableHead>
                  {canChange && (
                    <TableHead>
                      <span className="sr-only">Actions</span>
                    </TableHead>
                  )}
                </TableRow>
              </TableHeader>
              <TableBody>
                {list.map((secret) => (
                  <TableRow key={secret.name}>
                    <TableCell className="font-mono text-mono text-ink">
                      {secret.name}
                    </TableCell>
                    <TableCell className="text-ink">
                      <When value={secret.created_at} />
                    </TableCell>
                    <TableCell className="text-ink">
                      <When value={secret.updated_at} />
                    </TableCell>
                    {canChange && (
                      <TableCell>
                        <div className="flex justify-end gap-2">
                          <Button
                            variant="secondary"
                            size="sm"
                            aria-label={`Change the value of ${secret.name}`}
                            onClick={(event) =>
                              open(secret.name, event.currentTarget)
                            }
                          >
                            Change value
                          </Button>
                          <Button
                            variant="ghost"
                            size="sm"
                            aria-label={`Delete ${secret.name}`}
                            onClick={(event) => {
                              opener.current = event.currentTarget;
                              setRemoving(secret.name);
                            }}
                          >
                            Delete
                          </Button>
                        </div>
                      </TableCell>
                    )}
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {secrets.hasNextPage && (
            <Button
              variant="secondary"
              className="self-start"
              disabled={secrets.isFetchingNextPage}
              onClick={() => void secrets.fetchNextPage()}
            >
              {secrets.isFetchingNextPage ? "Loading more…" : "Load more"}
            </Button>
          )}
        </>
      )}
      {canChange && editing && (
        <SecretDialog
          key={editing.name ?? "new"}
          project={project}
          name={editing.name}
          known={list.map((s) => s.name)}
          open
          onOpenChange={(next) => !next && setEditing(null)}
          opener={opener}
          onSaved={(name, replaced) =>
            setStatus(
              replaced
                ? `The value of ${name} was replaced. Functions get it from their next call.`
                : `The secret ${name} was added. Functions get it from their next call.`,
            )
          }
        />
      )}
      <ConfirmDialog
        open={removing !== null}
        onOpenChange={(next) => !next && setRemoving(null)}
        title={`Delete ${removing ?? "the secret"}?`}
        description="Functions no longer get it from their next call. This cannot be undone."
        action="Delete secret"
        destructive
        onConfirm={() => remove(removing ?? "")}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (opener.current?.isConnected) {
            opener.current.focus();
          } else {
            heading.current?.focus();
          }
        }}
      />
    </div>
  );
}
