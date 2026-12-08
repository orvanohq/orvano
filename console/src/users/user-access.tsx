"use client";

import { useQueryClient } from "@tanstack/react-query";
import { useRouter } from "next/navigation";
import { useId, useRef, useState } from "react";
import { OrvanoApiError } from "orvano";

import type { User, UserIdentity, UserSession } from "@orvano/management";

import { FormAlert, type FormMessage } from "@/auth/form-problems";
import { TypeToConfirm } from "@/components/type-to-confirm";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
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
import { LoadFailed, MembersLoading } from "@/members/members-table";
import { SettingsSection } from "@/project-settings/settings-section";
import { authNav } from "@/shell/nav";
import { projectHref } from "@/shell/project-id";

import { useReturnFocus } from "./return-focus";
import {
  deleteUser,
  deleteUserIdentity,
  endUserSession,
  endUserSessions,
  formatTime,
  providerName,
  sessionMethodName,
  userKey,
  userSessionsKey,
  usersKey,
  useSaveUser,
  useUserSessionsQuery,
} from "./users";

type SectionProps = { project: string; user: User; canEdit: boolean };
type ListProps = SectionProps & { fallback: () => HTMLElement | null };

/**
 * Google and Apple accounts (spec 0027, AC-10): each linked account with Remove. A user with no email keeps the last
 * one, which the server refuses with `user.last_sign_in_method`; the alert says what to do instead.
 */
export function IdentitiesSection({
  project,
  user,
  canEdit,
  fallback,
}: ListProps) {
  const id = useId();
  const client = useQueryClient();
  const focus = useReturnFocus(fallback);
  const [removing, setRemoving] = useState<UserIdentity | null>(null);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const [status, setStatus] = useState("");

  const remove = async (identity: UserIdentity) => {
    setProblem(null);
    setStatus("");
    try {
      await deleteUserIdentity(project, user.id, identity.id);
      await client.invalidateQueries({ queryKey: userKey(project, user.id) });
      void client.invalidateQueries({
        queryKey: [...usersKey(project), "list"],
      });
      setStatus(`The ${providerName(identity.provider)} account was removed.`);
    } catch (failure) {
      if (
        failure instanceof OrvanoApiError &&
        failure.code === "user.last_sign_in_method"
      ) {
        setProblem({
          title: "This is the user's last way to sign in.",
          body: "The user has no email, so removing this account would leave no way to sign in. Give the user an email first, then remove it.",
        });
      } else {
        setProblem(problemOf(failure));
      }
    }
  };

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Google and Apple accounts"
      description="Accounts the user signs in with. A removed account links again when the user next signs in with it, under the usual rules."
    >
      <ActionAlert problem={problem} />
      {user.identities.length === 0 ? (
        <p className="text-body text-ink-muted">
          No Google or Apple account is linked.
        </p>
      ) : (
        <TableScroll label="Google and Apple accounts">
          <Table>
            <caption className="sr-only">
              Google and Apple accounts of this user
            </caption>
            <TableHeader>
              <TableRow className="hover:bg-transparent">
                <TableHead scope="col">Provider</TableHead>
                <TableHead scope="col">Email</TableHead>
                <TableHead scope="col">Name</TableHead>
                <TableHead scope="col">Linked</TableHead>
                <TableHead scope="col">Last sign in</TableHead>
                <TableHead scope="col">
                  <span className="sr-only">Actions</span>
                </TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {user.identities.map((identity) => (
                <TableRow key={identity.id}>
                  <TableCell>{providerName(identity.provider)}</TableCell>
                  <TableCell className="break-all">
                    {identity.email ?? (
                      <span className="text-ink-muted">None</span>
                    )}
                  </TableCell>
                  <TableCell>
                    {identity.name ?? (
                      <span className="text-ink-muted">None</span>
                    )}
                  </TableCell>
                  <TableCell className="whitespace-nowrap text-ink-muted">
                    <time dateTime={identity.created_at}>
                      {formatTime(identity.created_at)}
                    </time>
                  </TableCell>
                  <TableCell className="whitespace-nowrap text-ink-muted">
                    <time dateTime={identity.last_sign_in_at}>
                      {formatTime(identity.last_sign_in_at)}
                    </time>
                  </TableCell>
                  <TableCell className="text-right">
                    {canEdit && (
                      <Button
                        variant="ghost"
                        size="sm"
                        aria-label={`Remove the ${providerName(identity.provider)} account`}
                        onClick={(event) => {
                          focus.remember(event.currentTarget);
                          setRemoving(identity);
                        }}
                      >
                        Remove
                      </Button>
                    )}
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </TableScroll>
      )}
      <span role="status" className="text-small text-ink-muted empty:hidden">
        {status}
      </span>
      <ConfirmDialog
        open={removing !== null}
        onOpenChange={(open) => !open && setRemoving(null)}
        title={`Remove the ${removing ? providerName(removing.provider) : ""} account?`}
        description="The user can no longer sign in with it. Their other ways to sign in and their sessions stay."
        action="Remove account"
        destructive
        onConfirm={() => (removing ? remove(removing) : Promise.resolve())}
        onCloseAutoFocus={(event) => focus.restore(event)}
      />
    </SettingsSection>
  );
}

/** Sessions (spec 0027, AC-9): the user's live sessions, newest first, with End for one and End all. */
export function SessionsSection({
  project,
  user,
  canEdit,
  fallback,
}: ListProps) {
  const id = useId();
  const client = useQueryClient();
  const query = useUserSessionsQuery(project, user.id);
  const sessions = query.data?.pages.flatMap((page) => page.data) ?? [];
  const focus = useReturnFocus(fallback);
  const [ending, setEnding] = useState<UserSession | "all" | null>(null);
  const [confirmOpen, setConfirmOpen] = useState(false);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const [status, setStatus] = useState("");

  const end = async (target: UserSession | "all") => {
    setProblem(null);
    setStatus("");
    try {
      if (target === "all") {
        await endUserSessions(project, user.id);
      } else {
        await endUserSession(project, user.id, target.id);
      }
      setStatus(
        target === "all" ? "Every session ended." : "The session ended.",
      );
    } catch (failure) {
      setProblem(problemOf(failure));
    } finally {
      await client.invalidateQueries({
        queryKey: userSessionsKey(project, user.id),
      });
    }
  };

  const open = (target: UserSession | "all", button: HTMLElement) => {
    focus.remember(button);
    setEnding(target);
    setConfirmOpen(true);
  };

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Sessions"
      description="Where the user is signed in now. An ended session's tokens are refused from the next request."
      actions={
        canEdit &&
        sessions.length > 0 && (
          <Button
            variant="secondary"
            onClick={(event) => open("all", event.currentTarget)}
          >
            End all sessions
          </Button>
        )
      }
    >
      <ActionAlert problem={problem} />
      {query.isPending ? (
        <MembersLoading label="Loading sessions" />
      ) : query.isError ? (
        <LoadFailed error={query.error} retry={() => void query.refetch()} />
      ) : sessions.length === 0 ? (
        <p className="text-body text-ink-muted">
          The user is not signed in anywhere.
        </p>
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="Sessions">
            <Table>
              <caption className="sr-only">Live sessions of this user</caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Method</TableHead>
                  <TableHead scope="col">Address</TableHead>
                  <TableHead scope="col">User agent</TableHead>
                  <TableHead scope="col">Started</TableHead>
                  <TableHead scope="col">Last active</TableHead>
                  <TableHead scope="col">
                    <span className="sr-only">Actions</span>
                  </TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {sessions.map((session) => (
                  <TableRow key={session.id}>
                    <TableCell className="whitespace-nowrap">
                      {sessionMethodName(session.sign_in_method)}
                    </TableCell>
                    <TableCell className="font-mono text-small">
                      {session.ip ?? (
                        <span className="font-sans text-ink-muted">
                          Unknown
                        </span>
                      )}
                    </TableCell>
                    <TableCell className="max-w-xs text-small break-words">
                      {session.user_agent ?? (
                        <span className="text-ink-muted">Unknown</span>
                      )}
                    </TableCell>
                    <TableCell className="whitespace-nowrap text-ink-muted">
                      <time dateTime={session.created_at}>
                        {formatTime(session.created_at)}
                      </time>
                    </TableCell>
                    <TableCell className="whitespace-nowrap text-ink-muted">
                      <time dateTime={session.last_refreshed_at}>
                        {formatTime(session.last_refreshed_at)}
                      </time>
                    </TableCell>
                    <TableCell className="text-right">
                      {canEdit && (
                        <Button
                          variant="ghost"
                          size="sm"
                          aria-label={`End the session started ${formatTime(session.created_at)}`}
                          onClick={(event) =>
                            open(session, event.currentTarget)
                          }
                        >
                          End
                        </Button>
                      )}
                    </TableCell>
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
      <span role="status" className="text-small text-ink-muted empty:hidden">
        {status}
      </span>
      <ConfirmDialog
        open={confirmOpen}
        onOpenChange={setConfirmOpen}
        title={ending === "all" ? "End every session?" : "End this session?"}
        description={
          ending === "all"
            ? "The user is signed out everywhere and signs in again to continue."
            : "The user is signed out on that device and signs in again to continue there."
        }
        action={ending === "all" ? "End all sessions" : "End session"}
        destructive
        onConfirm={() => (ending ? end(ending) : Promise.resolve())}
        onCloseAutoFocus={(event) => focus.restore(event)}
      />
    </SettingsSection>
  );
}

/** Block or unblock (spec 0027, AC-7): blocking asks first, ends every session and refuses every sign in. */
export function BlockSection({ project, user, canEdit }: SectionProps) {
  const id = useId();
  const save = useSaveUser(project, user.id);
  const button = useRef<HTMLButtonElement>(null);
  const focus = useReturnFocus(() => button.current);
  const [confirmOpen, setConfirmOpen] = useState(false);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const [status, setStatus] = useState("");

  const change = async (blocked: boolean) => {
    setProblem(null);
    setStatus("");
    try {
      await save({ blocked });
      setStatus(
        blocked
          ? "The user is blocked. Every session ended."
          : "The user is unblocked.",
      );
    } catch (failure) {
      setProblem(problemOf(failure));
    }
  };

  return (
    <SettingsSection
      id={`${id}-title`}
      title={user.blocked ? "Unblock user" : "Block user"}
      description={
        user.blocked
          ? "The user is blocked: every sign in is refused. Unblocking lets them sign in again; it brings back no session."
          : "Blocking ends every session at once and refuses every sign in until you unblock the user."
      }
      actions={
        user.blocked ? (
          <Button
            ref={button}
            variant="secondary"
            disabled={!canEdit}
            onClick={() => void change(false)}
          >
            Unblock
          </Button>
        ) : (
          <Button
            ref={button}
            variant="destructive"
            disabled={!canEdit}
            onClick={(event) => {
              focus.remember(event.currentTarget);
              setConfirmOpen(true);
            }}
          >
            Block user
          </Button>
        )
      }
    >
      <ActionAlert problem={problem} />
      <span role="status" className="text-small text-ink-muted empty:hidden">
        {status}
      </span>
      <ConfirmDialog
        open={confirmOpen}
        onOpenChange={setConfirmOpen}
        title="Block this user?"
        description="Every session of the user ends now, and every way to sign in is refused until you unblock them."
        action="Block user"
        destructive
        onConfirm={() => change(true)}
        onCloseAutoFocus={(event) => focus.restore(event)}
      />
    </SettingsSection>
  );
}

/**
 * Delete user (spec 0027, AC-8): a dialog that says what goes and enables Delete only while the typed text equals
 * the email, or the user ID when there is none. Then back to the Users page.
 */
export function DeleteUserSection({ project, user, canEdit }: SectionProps) {
  const id = useId();
  const router = useRouter();
  const client = useQueryClient();
  const [open, setOpen] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const deleteButton = useRef<HTMLButtonElement>(null);
  const name = user.email ?? user.id;

  const change = (next: boolean) => {
    if (deleting) {
      return;
    }
    setMessage(null);
    setOpen(next);
  };

  const confirm = async () => {
    setMessage(null);
    setDeleting(true);
    try {
      await deleteUser(project, user.id);
      client.removeQueries({ queryKey: userKey(project, user.id) });
      void client.invalidateQueries({
        queryKey: [...usersKey(project), "list"],
      });
      router.push(projectHref(authNav.users.route, project));
    } catch (failure) {
      setDeleting(false);
      setMessage(problemOf(failure));
    }
  };

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Delete user"
      description="Removes the user with their sessions, email links, sign in codes and Google or Apple accounts for good."
      actions={
        <Button
          ref={deleteButton}
          variant="destructive"
          disabled={!canEdit}
          onClick={() => setOpen(true)}
        >
          Delete user
        </Button>
      }
    >
      <Dialog open={open} onOpenChange={change}>
        <DialogContent
          onCloseAutoFocus={(event) => {
            // Opened from state: give focus back to Delete user (WCAG 2.4.3); after a delete the page is leaving.
            event.preventDefault();
            deleteButton.current?.focus();
          }}
        >
          <DialogHeader>
            <DialogTitle>Delete this user?</DialogTitle>
            <DialogDescription>
              This removes the user, ends their sessions and forgets the emails
              sent to them. It cannot be undone; a later sign up with the same
              email makes a new user.
            </DialogDescription>
          </DialogHeader>
          <TypeToConfirm
            resourceName={name}
            actionLabel={deleting ? "Deleting…" : "Delete user"}
            onConfirm={() => void confirm()}
          >
            <FormAlert message={message} />
          </TypeToConfirm>
        </DialogContent>
      </Dialog>
    </SettingsSection>
  );
}
