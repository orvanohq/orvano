import { ReadOnlyNote } from "@/components/read-only-note";
import { announce } from "@/palette/store";
import { LoadMore } from "@/components/load-more";
import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2, Pencil, Plus, RefreshCw, Trash2 } from "lucide-react";
import { useId, useRef, useState } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";
import type { ApiKey } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { TextField } from "@/auth/text-field";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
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
import { loadFailed } from "@/components/states/load-failed";
import { TableSkeleton } from "@/components/states/loading";
import { nameSchema } from "@/projects/projects";

import { ApiKeyDialog } from "./api-key-dialog";
import {
  apiKeysKey,
  maskedSecret,
  renameApiKey,
  revokeApiKey,
  useApiKeysQuery,
  type KeyFilter,
} from "./api-keys";
import { RollKeyDialog } from "./roll-key-dialog";
import { SettingsSection } from "./settings-section";
import { When } from "@/components/when";
import { usePaletteAction } from "@/palette/intent";

/**
 * API keys (spec 0013, AC-19): the project's server keys, newest first, with a switch that also shows revoked and
 * expired ones. A developer or admin creates, renames, rolls and revokes; a viewer sees the table only. A secret is
 * shown once, by the create or roll dialog, and never here.
 */
export function ApiKeysSection({ project }: { project: string }) {
  const id = useId();
  const canChange = hasRole(useRole(), "developer");
  const [filter, setFilter] = useState<KeyFilter>("live");
  const keys = useApiKeysQuery(project, filter);
  const client = useQueryClient();
  const [creating, setCreating] = useState(false);
  const createButton = useRef<HTMLButtonElement>(null);
  // The row button that opened the rename, roll or revoke dialog.
  const opener = useRef<HTMLElement | null>(null);
  const [renaming, setRenaming] = useState<ApiKey | null>(null);
  const [rolling, setRolling] = useState<ApiKey | null>(null);
  const [revoking, setRevoking] = useState<ApiKey | null>(null);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  // The command palette's Create API key opens the same dialog (spec 0088).
  usePaletteAction("settings.create_api_key", () => setCreating(true), {
    enabled: canChange,
  });

  const revoke = async (key: ApiKey) => {
    setProblem(null);
    try {
      await revokeApiKey(project, key.id);
      await client.invalidateQueries({ queryKey: apiKeysKey(project) });
      announce("API key revoked.");
    } catch (error) {
      setProblem(problemOf(error));
    }
  };

  const openFrom =
    (set: (key: ApiKey) => void, key: ApiKey) => (button: HTMLElement) => {
      opener.current = button;
      set(key);
    };

  // Radix only refocuses a DialogTrigger, and these dialogs open from state. Focus goes back to the row button, or,
  // when the change took it away (a revoke, or a roll that hides Roll), to "Create API key" (WCAG 2.4.3).
  const returnFocus = (event: Event) => {
    event.preventDefault();
    const button = opener.current;
    opener.current = null;
    (button?.isConnected ? button : createButton.current)?.focus();
  };

  const rows = keys.data?.pages.flatMap((page) => page.data) ?? [];
  return (
    <SettingsSection
      id={`${id}-title`}
      title="API keys"
      description="Server keys for your backend. A key skips permission rules, so give it only the scopes it needs."
      actions={
        canChange && (
          <Button
            ref={createButton}
            variant="secondary"
            onClick={() => setCreating(true)}
          >
            <Plus aria-hidden="true" />
            Create API key
          </Button>
        )
      }
    >
      {!canChange && (
        <ReadOnlyNote text="You have read access. Developers and admins create, roll and revoke API keys." />
      )}
      <div className="flex items-center gap-2">
        <Checkbox
          id={`${id}-all`}
          role="switch"
          checked={filter === "all"}
          onCheckedChange={(on) => setFilter(on === true ? "all" : "live")}
        />
        <Label htmlFor={`${id}-all`} className="text-small font-normal">
          Show revoked and expired
        </Label>
      </div>
      <ActionAlert problem={problem} />
      {keys.isPending ? (
        <TableSkeleton label="Loading API keys" />
      ) : loadFailed(keys) ? (
        <LoadError error={keys.error} retry={() => void keys.refetch()} />
      ) : rows.length === 0 ? (
        <p className="text-body text-ink-muted">
          {canChange
            ? "No API keys yet. Create one for your backend. Never put a server key in an app or a web page."
            : "No API keys yet. The server keys of this project show here, never their secrets."}
        </p>
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="API keys">
            <Table>
              <caption className="sr-only">API keys of this project</caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Name</TableHead>
                  <TableHead scope="col">Key</TableHead>
                  <TableHead scope="col">Scopes</TableHead>
                  <TableHead scope="col">Created</TableHead>
                  <TableHead scope="col">Last used</TableHead>
                  <TableHead scope="col">Expires</TableHead>
                  {canChange && (
                    <TableHead scope="col">
                      <span className="sr-only">Actions</span>
                    </TableHead>
                  )}
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((key) => (
                  <KeyRow
                    key={key.id}
                    apiKey={key}
                    canChange={canChange}
                    onRename={openFrom(setRenaming, key)}
                    onRoll={openFrom(setRolling, key)}
                    onRevoke={openFrom(setRevoking, key)}
                  />
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          <p className="text-small text-ink-muted">
            Last used is updated at most every 5 minutes.
          </p>
          <LoadMore query={keys} />
        </div>
      )}
      {canChange && (
        <>
          <ApiKeyDialog
            project={project}
            open={creating}
            onOpenChange={setCreating}
            onCloseAutoFocus={(event) => {
              event.preventDefault();
              createButton.current?.focus();
            }}
          />
          <RenameKeyDialog
            key={renaming?.id ?? "none"}
            project={project}
            apiKey={renaming}
            onClose={() => setRenaming(null)}
            onCloseAutoFocus={returnFocus}
          />
          <RollKeyDialog
            project={project}
            apiKey={rolling}
            onClose={() => setRolling(null)}
            onCloseAutoFocus={returnFocus}
          />
          <ConfirmDialog
            open={revoking !== null}
            onOpenChange={(open) => !open && setRevoking(null)}
            title={`Revoke ${revoking?.name ?? "key"}?`}
            description="Every call made with this key fails at once. This cannot be undone."
            action="Revoke key"
            destructive
            onCloseAutoFocus={returnFocus}
            onConfirm={async () => {
              if (revoking) {
                await revoke(revoking);
              }
            }}
          />
        </>
      )}
    </SettingsSection>
  );
}

function KeyRow({
  apiKey,
  canChange,
  onRename,
  onRoll,
  onRevoke,
}: {
  apiKey: ApiKey;
  canChange: boolean;
  onRename: (button: HTMLElement) => void;
  onRoll: (button: HTMLElement) => void;
  onRevoke: (button: HTMLElement) => void;
}) {
  const live = apiKey.status === "live";
  const shown = apiKey.scopes.slice(0, 2);
  const more = apiKey.scopes.length - shown.length;
  return (
    <TableRow>
      <TableCell className="font-medium text-ink">
        <span className="flex flex-wrap items-center gap-2">
          {apiKey.name}
          {apiKey.status === "revoked" && (
            <Badge variant="danger">Revoked</Badge>
          )}
          {apiKey.status === "expired" && (
            <Badge variant="neutral">Expired</Badge>
          )}
        </span>
        {live && apiKey.rolled_to_id && apiKey.expires_at && (
          <span className="block text-small font-normal text-ink-muted">
            Replaced, works until <When value={apiKey.expires_at} />
          </span>
        )}
      </TableCell>
      <TableCell>
        <span className="font-mono text-mono-small text-ink">
          {maskedSecret(apiKey)}
        </span>
      </TableCell>
      <TableCell>
        <span className="flex flex-wrap items-center gap-1">
          {shown.map((scope) => (
            <Badge key={scope} variant="neutral">
              {scope}
            </Badge>
          ))}
          {more > 0 && (
            <details className="text-small text-ink-muted">
              <summary className="cursor-pointer rounded-sm focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none">
                +{more}
                <span className="sr-only"> more scopes</span>
              </summary>
              <span className="mt-1 block font-mono text-mono-small text-ink">
                {apiKey.scopes.join(", ")}
              </span>
            </details>
          )}
        </span>
      </TableCell>
      <TableCell className="text-ink-muted">
        <When value={apiKey.created_at} />
      </TableCell>
      <TableCell className="text-ink-muted">
        {apiKey.last_used_at ? <When value={apiKey.last_used_at} /> : "Never"}
      </TableCell>
      <TableCell className="text-ink-muted">
        {apiKey.expires_at ? <When value={apiKey.expires_at} /> : "Never"}
      </TableCell>
      {canChange && (
        <TableCell>
          {live && (
            <span className="flex justify-end gap-1">
              <Button
                variant="ghost"
                size="icon-sm"
                aria-label={`Rename ${apiKey.name}`}
                onClick={(event) => onRename(event.currentTarget)}
              >
                <Pencil aria-hidden="true" />
              </Button>
              {!apiKey.rolled_to_id && (
                <Button
                  variant="ghost"
                  size="icon-sm"
                  aria-label={`Roll ${apiKey.name}`}
                  onClick={(event) => onRoll(event.currentTarget)}
                >
                  <RefreshCw aria-hidden="true" />
                </Button>
              )}
              <Button
                variant="ghost"
                size="icon-sm"
                aria-label={`Revoke ${apiKey.name}`}
                onClick={(event) => onRevoke(event.currentTarget)}
              >
                <Trash2 aria-hidden="true" />
              </Button>
            </span>
          )}
        </TableCell>
      )}
    </TableRow>
  );
}

const renameSchema = z.object({ name: nameSchema });

/** "Rename key": the name is all that can change about a key. */
function RenameKeyDialog({
  project,
  apiKey,
  onClose,
  onCloseAutoFocus,
}: {
  project: string;
  apiKey: ApiKey | null;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<{ name: string }>({
    resolver: zodResolver(renameSchema),
    defaultValues: { name: apiKey?.name ?? "" },
  });
  const { errors, isSubmitting } = form.formState;

  const submit = form.handleSubmit(async (values) => {
    if (!apiKey) {
      return;
    }
    setMessage(null);
    try {
      await renameApiKey(project, apiKey.id, values.name);
      await client.invalidateQueries({ queryKey: apiKeysKey(project) });
      announce("API key renamed.");
      onClose();
    } catch (error) {
      setMessage(applyProblem(form, error, { name: "name" }));
    }
  });

  return (
    <Dialog
      open={apiKey !== null}
      onOpenChange={(open) => !open && !isSubmitting && onClose()}
    >
      <DialogContent onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader>
          <DialogTitle>Rename key</DialogTitle>
          <DialogDescription>
            The name is for people. The key, its scopes and its expiry stay as
            they are.
          </DialogDescription>
        </DialogHeader>
        <form noValidate onSubmit={submit} className="flex flex-col gap-4">
          <TextField
            label="Name"
            error={errors.name}
            errorId={`${id}-name-error`}
          >
            <Input
              id={`${id}-name`}
              aria-invalid={errors.name ? true : undefined}
              aria-describedby={`${id}-name-error`}
              aria-required="true"
              autoComplete="off"
              {...form.register("name")}
            />
          </TextField>
          <FormAlert message={message} />
          <DialogFooter>
            <Button
              type="button"
              variant="secondary"
              onClick={onClose}
              disabled={isSubmitting}
            >
              Cancel
            </Button>
            <Button type="submit" disabled={isSubmitting}>
              {isSubmitting && (
                <Loader2 aria-hidden="true" className="animate-spin" />
              )}
              Save
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
