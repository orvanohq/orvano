import { CopyButton } from "@/components/copy-button";
import { EmptyState } from "@/components/states/empty-state";
import { ReadOnlyNote } from "@/components/read-only-note";
import { LoadMore } from "@/components/load-more";
import { useQueryClient } from "@tanstack/react-query";
import { ArrowLeft, History, Loader2, Send } from "lucide-react";
import {
  Link,
  usePathname,
  useRouter,
  useSearchParams,
} from "@/router/navigation";
import { useId, useRef, useState } from "react";
import type {
  WebhookAttempt,
  WebhookHeader,
  WebhookMessage,
} from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Field, FieldLabel } from "@/components/ui/field";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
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
import { LoadError } from "@/components/states/load-error";
import { loadFailed } from "@/components/states/load-failed";
import { Loading, TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";
import { serviceNav } from "@/shell/nav";
import { projectHref } from "@/shell/project-id";

import { OffBanner } from "./off-banner";
import {
  errorLabels,
  isFinal,
  messageStatusLabels,
  messageStatuses,
  messageText,
  recoverChoices,
  recoverWebhook,
  replayMessage,
  sendTestEvent,
  useMessageQuery,
  useMessagesQuery,
  useWebhookQuery,
  webhooksKey,
} from "./webhooks";
import { When } from "@/components/when";
import { formatDate, whenText } from "@/lib/time";
import { paletteOpener, usePaletteAction } from "@/palette/intent";

const all = "all";

/**
 * One endpoint's deliveries (spec 0058, AC-18), at `?webhook=`: a status filter, the messages newest first, a panel
 * with the body and every try, and for developers Replay, Recover and Send test event. Viewers read only.
 */
export function DeliveriesView({
  project,
  webhook,
}: {
  project: string;
  webhook: string;
}) {
  const id = useId();
  const params = useSearchParams();
  const router = useRouter();
  const pathname = usePathname();
  const client = useQueryClient();
  const canChange = hasRole(useRole(), "developer");
  const status =
    messageStatuses.find((s) => s === params.get("status")) ?? null;
  const endpoint = useWebhookQuery(project, webhook);
  const messages = useMessagesQuery(project, webhook, status);
  const [open, setOpen] = useState<string | null>(null);
  const [recovering, setRecovering] = useState(false);
  const [sending, setSending] = useState(false);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const opener = useRef<HTMLElement | null>(null);

  const returnFocus = (event: Event) => {
    event.preventDefault();
    const target = opener.current;
    opener.current = null;
    target?.focus();
  };

  const setStatus = (next: string | null) => {
    const search = new URLSearchParams({ project, webhook });
    if (next) {
      search.set("status", next);
    }
    router.replace(`${pathname}?${search.toString()}`, { scroll: false });
  };

  const refresh = () =>
    client.invalidateQueries({ queryKey: webhooksKey(project) });

  const test = async (button: HTMLElement) => {
    setProblem(null);
    setNotice(null);
    setSending(true);
    try {
      const message = await sendTestEvent(project, webhook);
      await refresh();
      opener.current = button;
      setOpen(message.id);
    } catch (error) {
      setProblem(problemOf(error));
    } finally {
      setSending(false);
    }
  };

  // The command palette's Send test event runs the button's own function, with that button (spec 0088).
  usePaletteAction(
    "webhooks.send_test",
    () => {
      const button = paletteOpener("webhooks.send_test");
      if (button) {
        void test(button);
      }
    },
    {
      enabled: canChange && (endpoint.data?.enabled ?? false),
      ready: endpoint.data !== undefined && !sending,
      target: webhook,
    },
  );

  const rows = messages.data?.pages.flatMap((page) => page.data) ?? [];
  const url = endpoint.data?.url ?? "";
  return (
    <SettingsSection
      id={`${id}-title`}
      title="Deliveries"
      description={
        url
          ? `Every message to ${url} in the last 7 days, newest first. A failed try waits and tries again for up to 24 hours.`
          : "Every message to this endpoint in the last 7 days, newest first."
      }
      actions={
        <Button variant="secondary" asChild>
          <Link href={projectHref(serviceNav.webhooks.route, project)}>
            <ArrowLeft aria-hidden="true" />
            All webhooks
          </Link>
        </Button>
      }
    >
      {endpoint.isError ? (
        <LoadError
          error={endpoint.error}
          retry={() => void endpoint.refetch()}
        />
      ) : (
        <div className="flex flex-col gap-4">
          {endpoint.data && (
            <OffBanner
              project={project}
              webhook={endpoint.data}
              canChange={canChange}
            />
          )}
          {endpoint.data &&
            !endpoint.data.enabled &&
            endpoint.data.disabled_reason !== "failing" && (
              <p className="text-small text-ink">
                This endpoint is off, so nothing is sent to it.
                {canChange &&
                  " Turn it on with Edit on the Webhooks page. Recover failed works again then."}
              </p>
            )}
          <div className="flex flex-wrap items-end justify-between gap-4">
            <StatusFilter value={status} onChange={setStatus} />
            {canChange && endpoint.data && (
              <div className="flex flex-wrap gap-2">
                <Button
                  variant="secondary"
                  disabled={!endpoint.data.enabled}
                  onClick={(event) => {
                    opener.current = event.currentTarget;
                    setRecovering(true);
                  }}
                >
                  <History aria-hidden="true" />
                  Recover failed
                </Button>
                <Button
                  variant="secondary"
                  disabled={sending}
                  data-palette-opener="webhooks.send_test"
                  onClick={(event) => void test(event.currentTarget)}
                >
                  {sending ? (
                    <Loader2 aria-hidden="true" className="animate-spin" />
                  ) : (
                    <Send aria-hidden="true" />
                  )}
                  Send test event
                </Button>
              </div>
            )}
          </div>
          {!canChange && (
            <ReadOnlyNote text="Developers and admins can replay messages, recover failures and send test events." />
          )}
          <ActionAlert problem={problem} />
          <p role="status" className="empty:sr-only text-small text-ink">
            {notice}
          </p>
          {messages.isPending ? (
            <TableSkeleton label="Loading deliveries" />
          ) : loadFailed(messages) ? (
            <LoadError
              error={messages.error}
              retry={() => void messages.refetch()}
            />
          ) : rows.length === 0 ? (
            <EmptyState
              icon={Send}
              title={status ? "No message has this status" : "No messages yet"}
            >
              {status
                ? "Choose another status to see more."
                : endpoint.data && !endpoint.data.enabled
                  ? "This endpoint is off, so no event reaches it."
                  : "A message shows here when an event this endpoint listens to happens."}
            </EmptyState>
          ) : (
            <div className="flex flex-col gap-3">
              <TableScroll label="Deliveries">
                <Table>
                  <caption className="sr-only">
                    Messages to this endpoint, newest first
                  </caption>
                  <TableHeader>
                    <TableRow className="hover:bg-transparent">
                      <TableHead scope="col">Time</TableHead>
                      <TableHead scope="col">Event</TableHead>
                      <TableHead scope="col">Status</TableHead>
                      <TableHead scope="col" className="text-right">
                        Tries
                      </TableHead>
                      <TableHead scope="col">
                        <span className="sr-only">Details</span>
                      </TableHead>
                    </TableRow>
                  </TableHeader>
                  <TableBody>
                    {rows.map((message) => (
                      <MessageRow
                        key={message.id}
                        message={message}
                        onOpen={(target) => {
                          opener.current = target;
                          setOpen(message.id);
                        }}
                      />
                    ))}
                  </TableBody>
                </Table>
              </TableScroll>
              <LoadMore query={messages} />
            </div>
          )}
        </div>
      )}
      <MessageSheet
        project={project}
        webhook={webhook}
        message={open}
        canReplay={canChange && (endpoint.data?.enabled ?? false)}
        onClose={() => setOpen(null)}
        onCloseAutoFocus={returnFocus}
      />
      {canChange && (
        <RecoverDialog
          project={project}
          webhook={webhook}
          open={recovering}
          onClose={(result) => {
            setRecovering(false);
            if (result) {
              setNotice(result);
            }
          }}
          onCloseAutoFocus={returnFocus}
        />
      )}
    </SettingsSection>
  );
}

function StatusFilter({
  value,
  onChange,
}: {
  value: string | null;
  onChange: (value: string | null) => void;
}) {
  const id = useId();
  return (
    <Field className="w-56">
      <FieldLabel htmlFor={id}>Status</FieldLabel>
      <Select
        value={value ?? all}
        onValueChange={(next) => onChange(next === all ? null : next)}
      >
        <SelectTrigger id={id} className="w-full">
          <SelectValue />
        </SelectTrigger>
        <SelectContent>
          <SelectItem value={all}>Every status</SelectItem>
          {messageStatuses.map((status) => (
            <SelectItem key={status} value={status}>
              {messageStatusLabels[status]}
            </SelectItem>
          ))}
        </SelectContent>
      </Select>
    </Field>
  );
}

function MessageRow({
  message,
  onOpen,
}: {
  message: WebhookMessage;
  onOpen: (target: HTMLElement) => void;
}) {
  return (
    <TableRow>
      <TableCell className="whitespace-nowrap">
        <When value={message.created_at} />
      </TableCell>
      <TableCell className="font-mono text-mono-small">
        {message.event_type}
        {message.test && (
          <span className="ml-2 font-sans text-small text-ink-muted">
            (test)
          </span>
        )}
      </TableCell>
      <TableCell>
        {messageText(message)}
        {message.status === "retrying" && message.next_attempt_at && (
          <span className="block text-small text-ink-muted">
            Next try <When value={message.next_attempt_at} />
          </span>
        )}
      </TableCell>
      <TableCell className="text-right tabular-nums">
        {message.attempt_count}
      </TableCell>
      <TableCell className="text-right">
        <Button
          variant="ghost"
          size="sm"
          aria-label={`Details of the ${message.event_type} message from ${formatDate(message.created_at)}`}
          onClick={(event) => onOpen(event.currentTarget)}
        >
          Details
        </Button>
      </TableCell>
    </TableRow>
  );
}

/** One message in a side panel: the exact body sent and every try's request, response and latency, with Replay. */
function MessageSheet({
  project,
  webhook,
  message,
  canReplay,
  onClose,
  onCloseAutoFocus,
}: {
  project: string;
  webhook: string;
  message: string | null;
  canReplay: boolean;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const client = useQueryClient();
  const detail = useMessageQuery(project, webhook, message);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const [replaying, setReplaying] = useState(false);

  const replay = async () => {
    if (!message) {
      return;
    }
    setProblem(null);
    setReplaying(true);
    try {
      await replayMessage(project, webhook, message);
      await client.invalidateQueries({ queryKey: webhooksKey(project) });
    } catch (error) {
      setProblem(problemOf(error));
    } finally {
      setReplaying(false);
    }
  };

  const data = detail.data;
  return (
    <Sheet
      open={message !== null}
      onOpenChange={(next) => {
        if (!next) {
          setProblem(null);
          onClose();
        }
      }}
    >
      <SheetContent
        side="right"
        className="w-full sm:max-w-2xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle>Message</SheetTitle>
          <SheetDescription>
            {data
              ? `${data.event_type}, made ${whenText(data.created_at)}`
              : "One message to this endpoint"}
          </SheetDescription>
        </SheetHeader>
        <div className="flex flex-col gap-6 overflow-y-auto px-4 pb-6">
          {detail.isPending && <Loading thing="the message" className="pt-4" />}
          {detail.isError && (
            <LoadError
              error={detail.error}
              retry={() => void detail.refetch()}
            />
          )}
          {data && (
            <>
              <div className="flex flex-wrap items-center justify-between gap-3 pt-4">
                <p role="status" className="text-body text-ink">
                  {messageText(data)}
                  {!isFinal(data) && (
                    <span className="block text-small text-ink-muted">
                      This panel follows the message until it ends.
                    </span>
                  )}
                </p>
                {canReplay && isFinal(data) && (
                  <Button
                    variant="secondary"
                    disabled={replaying}
                    onClick={() => void replay()}
                  >
                    {replaying && (
                      <Loader2 aria-hidden="true" className="animate-spin" />
                    )}
                    Replay
                  </Button>
                )}
              </div>
              <ActionAlert problem={problem} />
              <dl className="grid grid-cols-[max-content_1fr] gap-x-4 gap-y-1 text-small">
                <dt className="text-ink-muted">Message ID</dt>
                <dd className="font-mono text-mono-small break-all text-ink">
                  {data.id}
                  <CopyButton value={data.id} label="Copy message ID" />
                </dd>
                <dt className="text-ink-muted">Event ID</dt>
                <dd className="font-mono text-mono-small break-all text-ink">
                  {data.event_id}
                  <CopyButton value={data.event_id} label="Copy event ID" />
                </dd>
              </dl>
              <section className="flex flex-col gap-2">
                <h3 className="text-small font-semibold text-ink">Body sent</h3>
                <pre
                  tabIndex={0}
                  aria-label="Body sent"
                  className="max-h-64 overflow-auto rounded-md border border-border bg-surface-subtle p-3 font-mono text-mono-small whitespace-pre-wrap break-all text-ink"
                >
                  {pretty(data.body)}
                </pre>
              </section>
              <section className="flex flex-col gap-3">
                <h3 className="text-small font-semibold text-ink">
                  Tries ({data.attempts.length})
                </h3>
                {data.attempts.length === 0 ? (
                  <p className="text-small text-ink-muted">No try yet.</p>
                ) : (
                  <ol className="flex flex-col gap-3">
                    {data.attempts.map((attempt) => (
                      <AttemptItem key={attempt.number} attempt={attempt} />
                    ))}
                  </ol>
                )}
              </section>
            </>
          )}
        </div>
      </SheetContent>
    </Sheet>
  );
}

const triggerLabels: Record<string, string> = {
  first: "First try",
  retry: "Retry",
  replay: "Replay",
};

function AttemptItem({ attempt }: { attempt: WebhookAttempt }) {
  const outcome =
    attempt.status === "succeeded"
      ? "Succeeded"
      : `Failed${attempt.error ? `: ${errorLabels[attempt.error] ?? attempt.error}` : ""}`;
  return (
    <li className="flex flex-col gap-2 rounded-md border border-border p-3">
      <p className="text-small text-ink">
        <span className="font-semibold">
          {attempt.number}. {triggerLabels[attempt.trigger] ?? attempt.trigger}
        </span>{" "}
        <When value={attempt.started_at} />, {outcome}
        {attempt.response_status ? ` (${attempt.response_status})` : ""}
        {attempt.duration_ms !== null ? `, ${attempt.duration_ms} ms` : ""}
      </p>
      <details>
        <summary className="cursor-pointer text-small text-ink">
          Request
        </summary>
        <p className="mt-2 font-mono text-mono-small break-all text-ink">
          {attempt.request_method} {attempt.request_url}
        </p>
        <Headers headers={attempt.request_headers} />
      </details>
      <details>
        <summary className="cursor-pointer text-small text-ink">
          Response
        </summary>
        {attempt.response_withheld ? (
          <p className="mt-2 text-small text-ink">
            Not kept: the address is reachable only because this server allows a
            private range.
          </p>
        ) : attempt.response_headers === null ? (
          <p className="mt-2 text-small text-ink">No response.</p>
        ) : (
          <>
            <Headers headers={attempt.response_headers} />
            <pre className="mt-2 max-h-48 overflow-auto rounded-md border border-border bg-surface-subtle p-2 font-mono text-mono-small whitespace-pre-wrap break-all text-ink">
              {attempt.response_body || "(empty body)"}
            </pre>
            {attempt.response_truncated && (
              <p className="mt-1 text-small text-ink-muted">
                Only the first 4 KiB is kept.
              </p>
            )}
          </>
        )}
      </details>
    </li>
  );
}

function Headers({ headers }: { headers: WebhookHeader[] }) {
  if (headers.length === 0) {
    return <p className="mt-2 text-small text-ink-muted">No headers.</p>;
  }
  return (
    <dl className="mt-2 grid grid-cols-[max-content_1fr] gap-x-3 font-mono text-mono-small">
      {headers.map((header, index) => (
        <div key={`${header.name}-${index}`} className="contents">
          <dt className="text-ink-muted">{header.name}</dt>
          <dd className="break-all text-ink">{header.value}</dd>
        </div>
      ))}
    </dl>
  );
}

function pretty(body: string): string {
  try {
    return JSON.stringify(JSON.parse(body), null, 2);
  } catch {
    return body;
  }
}

/** "Recover failed" (AC-11): every failed message made since the picked time, sent again in order. */
function RecoverDialog({
  project,
  webhook,
  open,
  onClose,
  onCloseAutoFocus,
}: {
  project: string;
  webhook: string;
  open: boolean;
  onClose: (result: string | null) => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [hours, setHours] = useState<string>(recoverChoices[0].value);
  const [pending, setPending] = useState(false);
  const [problem, setProblem] = useState<ActionProblem | null>(null);

  const close = (result: string | null) => {
    setHours(recoverChoices[0].value);
    setProblem(null);
    onClose(result);
  };

  const submit = async (event: React.FormEvent) => {
    event.preventDefault();
    setProblem(null);
    setPending(true);
    try {
      const since = new Date(Date.now() - Number(hours) * 3_600_000);
      const result = await recoverWebhook(project, webhook, since);
      await client.invalidateQueries({ queryKey: webhooksKey(project) });
      close(
        result.replayed === 0 && result.skipped === 0
          ? "No failed message to recover in that time."
          : `Sending ${result.replayed} failed ${result.replayed === 1 ? "message" : "messages"} again.${result.skipped > 0 ? ` ${result.skipped} more wait: the queue is full.` : ""}`,
      );
    } catch (error) {
      setProblem(problemOf(error));
    } finally {
      setPending(false);
    }
  };

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => !next && !pending && close(null)}
    >
      <DialogContent size="lg" onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader>
          <DialogTitle>Recover failed messages?</DialogTitle>
          <DialogDescription>
            Orvano sends every failed message made in that time again, oldest
            first, with the same webhook-id, so a receiver that saw one already
            can drop it.
          </DialogDescription>
        </DialogHeader>
        <form onSubmit={(e) => void submit(e)} className="flex flex-col gap-4">
          <fieldset className="flex flex-col gap-2">
            <legend className="mb-1 text-small font-medium text-ink">
              Failed messages made in
            </legend>
            {recoverChoices.map((choice) => (
              <label
                key={choice.value}
                className="flex items-center gap-2 text-small text-ink"
              >
                <input
                  type="radio"
                  name={`${id}-since`}
                  value={choice.value}
                  checked={hours === choice.value}
                  onChange={() => setHours(choice.value)}
                  className="size-4 accent-primary"
                />
                {choice.label}
              </label>
            ))}
          </fieldset>
          <ActionAlert problem={problem} />
          <DialogFooter>
            <Button
              type="button"
              variant="secondary"
              onClick={() => close(null)}
              disabled={pending}
            >
              Cancel
            </Button>
            <Button type="submit" disabled={pending}>
              {pending && (
                <Loader2 aria-hidden="true" className="animate-spin" />
              )}
              Recover
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
