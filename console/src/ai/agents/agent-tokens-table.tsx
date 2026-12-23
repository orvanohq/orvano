import { announce } from "@/palette/store";
import { LoadMore } from "@/components/load-more";
import { Link } from "@/router/navigation";
import { useQueryClient } from "@tanstack/react-query";
import { Plus, Trash2 } from "lucide-react";
import { useId, useRef, useState } from "react";
import type { AgentToken } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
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
import {
  Tooltip,
  TooltipContent,
  TooltipTrigger,
} from "@/components/ui/tooltip";
import { LoadError } from "@/components/states/load-error";
import { loadFailed } from "@/components/states/load-failed";
import { TableSkeleton } from "@/components/states/loading";

import { SettingsSection } from "@/project-settings/settings-section";

import { AgentTokenDialog } from "./agent-token-dialog";
import {
  activityHref,
  adminScope,
  agentTokensKey,
  maskedToken,
  revokeAgentToken,
  revokeReasons,
  tokenSource,
  useAgentTokensQuery,
  type TokenFilter,
} from "./agent-tokens";
import { When } from "@/components/when";
import { usePaletteAction } from "@/palette/intent";

/**
 * Connected agents (spec 0033, AC-22; moved to the AI area by spec 0080, AC-9): the project's agent tokens, newest
 * first, with a switch that also shows revoked and expired ones, and where each came from. A developer or admin issues
 * and revokes; every role gets each token's Activity link. A token is shown once, by the issue dialog, and never here.
 */
export function AgentTokensTable({ project }: { project: string }) {
  const id = useId();
  const role = useRole();
  const canChange = hasRole(role, "developer");
  const [filter, setFilter] = useState<TokenFilter>("live");
  const tokens = useAgentTokensQuery(project, filter);
  const client = useQueryClient();
  const [creating, setCreating] = useState(false);
  const createButton = useRef<HTMLButtonElement>(null);
  // The row button that opened the revoke dialog.
  const opener = useRef<HTMLElement | null>(null);
  const [revoking, setRevoking] = useState<AgentToken | null>(null);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  // The command palette's Issue agent token opens the same dialog (spec 0088).
  usePaletteAction("ai.issue_token", () => setCreating(true), {
    enabled: canChange,
  });

  const revoke = async (token: AgentToken) => {
    setProblem(null);
    try {
      await revokeAgentToken(project, token.id);
      await client.invalidateQueries({ queryKey: agentTokensKey(project) });
      announce("Agent token revoked.");
    } catch (error) {
      setProblem(problemOf(error));
    }
  };

  // The revoke dialog opens from state: focus goes back to the row button, or, when the revoke took it away, to
  // "Issue agent token" (WCAG 2.4.3).
  const returnFocus = (event: Event) => {
    event.preventDefault();
    const button = opener.current;
    opener.current = null;
    (button?.isConnected ? button : createButton.current)?.focus();
  };

  const rows = tokens.data?.pages.flatMap((page) => page.data) ?? [];
  return (
    <SettingsSection
      id={`${id}-title`}
      title="Connected agents"
      description="Short lived tokens for coding agents. An agent gets only the scopes you choose, never more than your own role, and every change it makes is in the audit log under its name."
      actions={
        canChange && (
          <Button
            ref={createButton}
            variant="secondary"
            onClick={() => setCreating(true)}
          >
            <Plus aria-hidden="true" />
            Issue agent token
          </Button>
        )
      }
    >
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
      {tokens.isPending ? (
        <TableSkeleton label="Loading agent tokens" />
      ) : loadFailed(tokens) ? (
        <LoadError error={tokens.error} retry={() => void tokens.refetch()} />
      ) : rows.length === 0 ? (
        <p className="text-body text-ink-muted">
          {canChange
            ? "No agents yet. Connect your editor with the command above, or issue a token by hand."
            : "No agents yet. The coding agents connected to this project show here."}
        </p>
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="Connected agents">
            <Table>
              <caption className="sr-only">
                Agents connected to this project
              </caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Name</TableHead>
                  <TableHead scope="col">Token</TableHead>
                  <TableHead scope="col">Scopes</TableHead>
                  <TableHead scope="col">Issued by</TableHead>
                  <TableHead scope="col">Source</TableHead>
                  <TableHead scope="col">Created</TableHead>
                  <TableHead scope="col">Last used</TableHead>
                  <TableHead scope="col">Expires</TableHead>
                  <TableHead scope="col">
                    <span className="sr-only">Actions</span>
                  </TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((token) => (
                  <TokenRow
                    key={token.id}
                    project={project}
                    token={token}
                    canChange={canChange}
                    onRevoke={(button) => {
                      opener.current = button;
                      setRevoking(token);
                    }}
                  />
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          <p className="text-small text-ink-muted">
            Last used is updated at most every 5 minutes.
          </p>
          <LoadMore query={tokens} />
        </div>
      )}
      {canChange && (
        <>
          <AgentTokenDialog
            project={project}
            open={creating}
            onOpenChange={setCreating}
            onCloseAutoFocus={(event) => {
              event.preventDefault();
              createButton.current?.focus();
            }}
          />
          <ConfirmDialog
            open={revoking !== null}
            onOpenChange={(open) => !open && setRevoking(null)}
            title={`Revoke ${revoking?.name ?? "token"}?`}
            description="The agent's next call fails. This cannot be undone."
            action="Revoke token"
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

function TokenRow({
  project,
  token,
  canChange,
  onRevoke,
}: {
  project: string;
  token: AgentToken;
  canChange: boolean;
  onRevoke: (button: HTMLElement) => void;
}) {
  const live = token.status === "live";
  const scopes = token.scopes.filter((s) => s !== adminScope);
  const shown = scopes.slice(0, 2);
  const more = scopes.length - shown.length;
  return (
    <TableRow>
      <TableCell className="font-medium text-ink">
        <span className="flex flex-wrap items-center gap-2">
          {token.name}
          {token.status === "revoked" && (
            <Badge variant="danger">Revoked</Badge>
          )}
          {token.status === "expired" && (
            <Badge variant="neutral">Expired</Badge>
          )}
        </span>
        {token.status === "revoked" && token.revoked_reason && (
          <span className="block text-small font-normal text-ink-muted">
            {revokeReasons[token.revoked_reason] ?? "Revoked"}
          </span>
        )}
      </TableCell>
      <TableCell>
        <span className="font-mono text-mono-small text-ink">
          {maskedToken(token)}
        </span>
      </TableCell>
      <TableCell>
        <span className="flex flex-wrap items-center gap-1">
          {token.scopes.includes(adminScope) && (
            <Badge variant="warning">Admin</Badge>
          )}
          {token.dry_run_only && <Badge variant="brand">Dry run only</Badge>}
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
                {scopes.join(", ")}
              </span>
            </details>
          )}
        </span>
      </TableCell>
      <TableCell className="text-ink-muted">
        {token.issued_by.name ?? "A removed account"}
      </TableCell>
      <TableCell className="text-ink-muted">
        <TokenSource token={token} />
      </TableCell>
      <TableCell className="text-ink-muted">
        <When value={token.created_at} />
      </TableCell>
      <TableCell className="text-ink-muted">
        {token.last_used_at ? <When value={token.last_used_at} /> : "Never"}
      </TableCell>
      <TableCell className="text-ink-muted">
        <When value={token.expires_at} />
      </TableCell>
      <TableCell>
        <span className="flex items-center justify-end gap-1">
          <Button variant="ghost" size="sm" asChild>
            <Link href={activityHref(project, token)}>
              Activity
              <span className="sr-only"> of {token.name}</span>
            </Link>
          </Button>
          {canChange && live && (
            <Button
              variant="ghost"
              size="icon-sm"
              aria-label={`Revoke ${token.name}`}
              onClick={(event) => onRevoke(event.currentTarget)}
            >
              <Trash2 aria-hidden="true" />
            </Button>
          )}
        </span>
      </TableCell>
    </TableRow>
  );
}

/**
 * Where a token came from (spec 0063, AC-23; spec 0080, AC-9): "OAuth: <client name>" for one an MCP client got by
 * signing in, with its `client_id` in a tooltip on a focusable trigger and a note when the client row is gone;
 * "Local: <editor>" for an `orvano mcp` session; else "Console or CLI". The names are plain text.
 */
function TokenSource({ token }: { token: AgentToken }) {
  const source = tokenSource(token);
  if (source.kind === "person") {
    return <>Console or CLI</>;
  }
  if (source.kind === "local") {
    return <>Local: {source.editor}</>;
  }
  const client = source.client;
  const label = client.name ?? "a removed client";
  const clientId = client.client_id ?? client.id;
  return (
    <span className="flex flex-col gap-0.5">
      <Tooltip>
        <TooltipTrigger asChild>
          <button
            type="button"
            aria-label={`OAuth: ${label}, client ID ${clientId}`}
            className="w-fit cursor-default rounded-sm text-left break-words focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
          >
            OAuth: {label}
          </button>
        </TooltipTrigger>
        <TooltipContent className="max-w-80 font-mono break-all">
          {clientId}
        </TooltipContent>
      </Tooltip>
      {client.name === null && (
        <span className="text-small text-ink-muted">Client removed</span>
      )}
    </span>
  );
}
