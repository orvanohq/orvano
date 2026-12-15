import { useQueryClient } from "@tanstack/react-query";
import { KeyRound, ListChecks, Pencil, Plus, Trash2 } from "lucide-react";
import { Link, useSearchParams } from "@/router/navigation";
import { useEffect, useId, useRef, useState } from "react";
import { OrvanoApiError } from "orvano";
import type { Webhook } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { PageHeader } from "@/components/page-header";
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
import { serviceNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { DeliveriesView } from "./deliveries";
import { OffBanner } from "./off-banner";
import { RotateDialog } from "./rotate-dialog";
import { WebhookDialog } from "./webhook-dialog";
import {
  deleteWebhook,
  deliveryText,
  useEventTypesQuery,
  useWebhooksQuery,
  webhookQuery,
  webhooksKey,
} from "./webhooks";
import { Page } from "@/components/page";
import { anyTarget, usePaletteAction } from "@/palette/intent";
import { announce } from "@/palette/store";

const item = serviceNav.webhooks;

/**
 * `/console/project/webhooks/` (spec 0057, AC-23); with `?webhook=` one endpoint's deliveries (spec 0058, AC-18). The
 * guard has already loaded the project.
 */
export function WebhooksPage() {
  const project = useGuardedProjectId();
  const webhook = useSearchParams().get("webhook");
  return (
    <Page width="full">
      <PageHeader title={item.title} description={item.description} />
      {webhook ? (
        <DeliveriesView key={webhook} project={project} webhook={webhook} />
      ) : (
        <WebhooksSection project={project} />
      )}
    </Page>
  );
}

function deliveriesHref(project: string, webhook: string): string {
  return `${item.route}?${new URLSearchParams({ project, webhook }).toString()}`;
}

/**
 * The project's webhooks: URL, patterns, on or off and the last delivery in words; Add, Edit, Rotate secret and a
 * confirmed Delete that names the URL for developers and admins. Viewers read the list.
 */
function WebhooksSection({ project }: { project: string }) {
  const id = useId();
  const canChange = hasRole(useRole(), "developer");
  const webhooks = useWebhooksQuery(project);
  const types = useEventTypesQuery(project);
  const client = useQueryClient();
  const addButton = useRef<HTMLButtonElement>(null);
  // The control that opened a dialog, to give focus back to when it closes (WCAG 2.4.3).
  const opener = useRef<HTMLElement | null>(null);
  const [dialog, setDialog] = useState<{
    open: boolean;
    editing: Webhook | null;
  }>({ open: false, editing: null });
  const [rotating, setRotating] = useState<Webhook | null>(null);
  const [removing, setRemoving] = useState<Webhook | null>(null);
  const [problem, setProblem] = useState<ActionProblem | null>(null);

  const returnFocus = (event: Event) => {
    event.preventDefault();
    const target = opener.current;
    opener.current = null;
    if (target && target.isConnected) {
      target.focus();
    } else {
      addButton.current?.focus();
    }
  };

  const remove = async (webhook: Webhook) => {
    setProblem(null);
    try {
      await deleteWebhook(project, webhook.id);
      await client.invalidateQueries({ queryKey: webhooksKey(project) });
    } catch (error) {
      setProblem(problemOf(error));
    }
  };

  const rows = webhooks.data?.pages.flatMap((page) => page.data) ?? [];

  const add = () => {
    opener.current = addButton.current;
    setDialog({ open: true, editing: null });
  };
  /** The webhook a palette action names: from the loaded pages, else read once (spec 0088). */
  // The page stays mounted across a project switch, so a read that answers late checks it is still in its project.
  const projectNow = useRef(project);
  useEffect(() => {
    projectNow.current = project;
  });
  const find = async (target: string | null): Promise<Webhook | null> => {
    const loaded = rows.find((w) => w.id === target);
    if (loaded || target === null) {
      return loaded ?? null;
    }
    const asked = project;
    try {
      const webhook = await client.fetchQuery(webhookQuery(asked, target));
      return projectNow.current === asked ? webhook : null;
    } catch (error) {
      if (projectNow.current !== asked) {
        return null;
      }
      announce(
        error instanceof OrvanoApiError && error.status === 404
          ? "That webhook no longer exists."
          : "Could not load the webhook. Try again from the page.",
      );
      return null;
    }
  };
  // The command palette's webhook actions run the buttons' own functions once the event types are read (spec 0088).
  const ready = types.data !== undefined;
  usePaletteAction("webhooks.add", add, { enabled: canChange, ready });
  usePaletteAction(
    "webhooks.rotate_secret",
    (target) =>
      void find(target).then((webhook) => webhook && setRotating(webhook)),
    { enabled: canChange, ready, target: anyTarget },
  );
  usePaletteAction(
    "webhooks.delete",
    (target) =>
      void find(target).then((webhook) => webhook && setRemoving(webhook)),
    { enabled: canChange, ready, target: anyTarget },
  );

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Endpoints"
      description="Orvano posts each matching event of this project to these URLs, signed with the endpoint's secret. A failed message is tried again for up to 24 hours."
      actions={
        canChange && (
          <Button
            ref={addButton}
            variant="secondary"
            disabled={!types.data}
            onClick={add}
          >
            <Plus aria-hidden="true" />
            Add webhook
          </Button>
        )
      }
    >
      {!canChange && (
        <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
          Developers and admins can add, change and delete webhooks.
        </p>
      )}
      <ActionAlert problem={problem} />
      {rows.map((webhook) => (
        <OffBanner
          key={webhook.id}
          project={project}
          webhook={webhook}
          canChange={canChange}
        />
      ))}
      {webhooks.isPending ? (
        <TableSkeleton label="Loading webhooks" />
      ) : webhooks.isError ? (
        <LoadError
          error={webhooks.error}
          retry={() => void webhooks.refetch()}
        />
      ) : rows.length === 0 ? (
        <p className="text-body text-ink-muted">No webhooks yet.</p>
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="Webhooks">
            <Table>
              <caption className="sr-only">Webhooks of this project</caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">URL</TableHead>
                  <TableHead scope="col">Events</TableHead>
                  <TableHead scope="col">Status</TableHead>
                  <TableHead scope="col">Last delivery</TableHead>
                  <TableHead scope="col">
                    <span className="sr-only">Actions</span>
                  </TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((webhook) => (
                  <TableRow key={webhook.id}>
                    <TableCell>
                      <span className="block max-w-80 truncate font-mono text-mono-small text-ink">
                        {webhook.url}
                      </span>
                      {webhook.description && (
                        <span className="block max-w-80 truncate text-small text-ink-muted">
                          {webhook.description}
                        </span>
                      )}
                    </TableCell>
                    <TableCell className="font-mono text-mono-small">
                      {webhook.events.join(", ")}
                    </TableCell>
                    <TableCell>
                      {webhook.enabled
                        ? "On"
                        : webhook.disabled_reason === "failing"
                          ? "Off, kept failing"
                          : "Off"}
                    </TableCell>
                    <TableCell>{deliveryText(webhook.last_delivery)}</TableCell>
                    <TableCell>
                      <span className="flex justify-end gap-1">
                        <Button
                          variant="ghost"
                          size="icon-sm"
                          aria-label={`Deliveries of ${webhook.url}`}
                          asChild
                        >
                          <Link href={deliveriesHref(project, webhook.id)}>
                            <ListChecks aria-hidden="true" />
                          </Link>
                        </Button>
                        {canChange && (
                          <>
                            <Button
                              variant="ghost"
                              size="icon-sm"
                              aria-label={`Edit ${webhook.url}`}
                              disabled={!types.data}
                              onClick={(event) => {
                                opener.current = event.currentTarget;
                                setDialog({ open: true, editing: webhook });
                              }}
                            >
                              <Pencil aria-hidden="true" />
                            </Button>
                            <Button
                              variant="ghost"
                              size="icon-sm"
                              aria-label={`Rotate the secret of ${webhook.url}`}
                              onClick={(event) => {
                                opener.current = event.currentTarget;
                                setRotating(webhook);
                              }}
                            >
                              <KeyRound aria-hidden="true" />
                            </Button>
                            <Button
                              variant="ghost"
                              size="icon-sm"
                              aria-label={`Delete ${webhook.url}`}
                              onClick={(event) => {
                                opener.current = event.currentTarget;
                                setRemoving(webhook);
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
          {webhooks.hasNextPage && (
            <div>
              <Button
                variant="secondary"
                disabled={webhooks.isFetchingNextPage}
                onClick={() => void webhooks.fetchNextPage()}
              >
                Load more
              </Button>
            </div>
          )}
        </div>
      )}
      {canChange && types.data && (
        <>
          <WebhookDialog
            key={dialog.editing?.id ?? "new"}
            project={project}
            open={dialog.open}
            editing={dialog.editing}
            types={types.data.data}
            onOpenChange={(open) => setDialog((d) => ({ ...d, open }))}
            onCloseAutoFocus={returnFocus}
          />
          <RotateDialog
            project={project}
            webhook={rotating}
            onClose={() => setRotating(null)}
            onCloseAutoFocus={returnFocus}
          />
          <ConfirmDialog
            open={removing !== null}
            onOpenChange={(open) => !open && setRemoving(null)}
            onCloseAutoFocus={returnFocus}
            title="Delete this webhook?"
            description={`Orvano stops posting to ${removing?.url ?? ""} and deletes its messages. Your server keeps what it already received.`}
            action="Delete webhook"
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
