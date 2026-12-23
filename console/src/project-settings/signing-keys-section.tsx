import { ReadOnlyNote } from "@/components/read-only-note";
import { announce } from "@/palette/store";
import { useQueryClient } from "@tanstack/react-query";
import { Check, Copy, RefreshCw, Trash2 } from "lucide-react";
import { useId, useRef, useState } from "react";

import type { SigningKey } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { Badge } from "@/components/ui/badge";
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

import { RotateKeyDialog } from "./rotate-key-dialog";
import { SettingsSection } from "./settings-section";
import {
  revokeSigningKey,
  signingKeysKey,
  useSigningKeysQuery,
} from "./signing-keys";
import { When } from "@/components/when";
import { usePaletteAction } from "@/palette/intent";

/**
 * Signing keys (spec 0016, AC-21): the keys that sign the project's end user access tokens, current and retiring,
 * newest first. A developer or admin rotates the key (optionally revoking the old one at once) and revokes a retiring
 * key; a viewer sees the table only. Only public parts ever reach the console.
 */
export function SigningKeysSection({ project }: { project: string }) {
  const id = useId();
  const canChange = hasRole(useRole(), "developer");
  const keys = useSigningKeysQuery(project);
  const client = useQueryClient();
  const [rotating, setRotating] = useState(false);
  const rotateButton = useRef<HTMLButtonElement>(null);
  const opener = useRef<HTMLElement | null>(null);
  const [revoking, setRevoking] = useState<SigningKey | null>(null);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  // The command palette's Rotate signing key opens the same dialog (spec 0088).
  usePaletteAction("settings.rotate_signing_key", () => setRotating(true), {
    enabled: canChange,
  });

  const revoke = async (key: SigningKey) => {
    setProblem(null);
    try {
      await revokeSigningKey(project, key.id);
      await client.invalidateQueries({ queryKey: signingKeysKey(project) });
      announce("Signing key revoked.");
    } catch (error) {
      setProblem(problemOf(error));
    }
  };

  // The revoke dialog opens from state; focus goes back to its row button, or to "Rotate key" once the row is gone.
  const returnFocus = (event: Event) => {
    event.preventDefault();
    const button = opener.current;
    opener.current = null;
    (button?.isConnected ? button : rotateButton.current)?.focus();
  };

  const rows = keys.data ?? [];
  return (
    <SettingsSection
      id={`${id}-title`}
      title="Signing keys"
      description="The keys that sign your users' access tokens. Your backend can check tokens with the project's public keys (JWKS)."
      actions={
        canChange && (
          <Button
            ref={rotateButton}
            variant="secondary"
            onClick={() => setRotating(true)}
          >
            <RefreshCw aria-hidden="true" />
            Rotate key
          </Button>
        )
      }
    >
      {!canChange && (
        <ReadOnlyNote text="You have read access. Developers and admins rotate and revoke signing keys." />
      )}
      <ActionAlert problem={problem} />
      {keys.isPending ? (
        <TableSkeleton label="Loading signing keys" />
      ) : keys.isError ? (
        <LoadError error={keys.error} retry={() => void keys.refetch()} />
      ) : rows.length === 0 ? (
        <p className="text-body text-ink-muted">
          This project&apos;s first key is being made. Refresh in a moment.
        </p>
      ) : (
        <TableScroll label="Signing keys">
          <Table>
            <caption className="sr-only">Signing keys of this project</caption>
            <TableHeader>
              <TableRow className="hover:bg-transparent">
                <TableHead scope="col">Key ID</TableHead>
                <TableHead scope="col">Status</TableHead>
                <TableHead scope="col">Created</TableHead>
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
                  signingKey={key}
                  canChange={canChange}
                  onRevoke={(button) => {
                    opener.current = button;
                    setRevoking(key);
                  }}
                />
              ))}
            </TableBody>
          </Table>
        </TableScroll>
      )}
      {canChange && (
        <>
          <RotateKeyDialog
            project={project}
            open={rotating}
            onOpenChange={setRotating}
            onCloseAutoFocus={(event) => {
              event.preventDefault();
              rotateButton.current?.focus();
            }}
          />
          <ConfirmDialog
            open={revoking !== null}
            onOpenChange={(open) => !open && setRevoking(null)}
            title="Revoke this signing key?"
            description="Access tokens signed by this key stop working at once. Users stay signed in: their apps refresh and get tokens signed by the current key."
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
  signingKey,
  canChange,
  onRevoke,
}: {
  signingKey: SigningKey;
  canChange: boolean;
  onRevoke: (button: HTMLElement) => void;
}) {
  const [copied, setCopied] = useState(false);
  const retiring = signingKey.status === "retiring";
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(signingKey.id);
      setCopied(true);
    } catch {
      // Some browsers refuse the clipboard; the ID stays selectable.
    }
  };

  return (
    <TableRow>
      <TableCell>
        <span className="flex items-center gap-1">
          <span className="font-mono text-mono-small text-ink">
            {signingKey.id}
          </span>
          <Button
            variant="ghost"
            size="icon-sm"
            aria-label={`Copy key ID ${signingKey.id}`}
            onClick={() => void copy()}
          >
            {copied ? (
              <Check aria-hidden="true" />
            ) : (
              <Copy aria-hidden="true" />
            )}
          </Button>
          <span role="status" aria-live="polite" className="sr-only">
            {copied ? "The key ID was copied." : ""}
          </span>
        </span>
      </TableCell>
      <TableCell>
        {retiring && signingKey.retires_at ? (
          <Badge variant="warning">
            Retiring until <When value={signingKey.retires_at} />
          </Badge>
        ) : (
          <Badge variant="success">Current</Badge>
        )}
      </TableCell>
      <TableCell className="text-ink-muted">
        <When value={signingKey.created_at} />
      </TableCell>
      {canChange && (
        <TableCell>
          {retiring && (
            <span className="flex justify-end">
              <Button
                variant="ghost"
                size="icon-sm"
                aria-label={`Revoke key ${signingKey.id}`}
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
