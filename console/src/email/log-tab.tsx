import { Mail } from "lucide-react";
import { EmptyState } from "@/components/states/empty-state";
import { LoadMore } from "@/components/load-more";
import { CircleCheck, CircleSlash, CircleX, Clock, X } from "lucide-react";
import { usePathname, useRouter, useSearchParams } from "@/router/navigation";
import { useEffect, useId, useRef, useState } from "react";

import type { EmailMessage, EmailSendId } from "@orvano/management";

import { kindLabels } from "@/auth-email/templates";
import { Button } from "@/components/ui/button";
import { Field, FieldDescription, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import { LoadError } from "@/components/states/load-error";
import { loadFailed } from "@/components/states/load-failed";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";

import {
  logSourceLabels,
  logSources,
  logStatusLabels,
  logStatuses,
  readLogFilters,
  useLogQuery,
  useSendSubjectQuery,
  type LogFilters,
} from "./messages";
import { useUserSearchQuery } from "./sends";
import { When } from "@/components/when";

const all = "all";

/**
 * Email, Log (spec 0056, AC-20): the project's emails newest first (time, recipient, what, status, attempts, error),
 * filtered by status, source, user and send, every filter in the page address so "View log" can set `?send_id=`.
 * Every role reads it.
 */
export function LogTab({ project }: { project: string }) {
  const id = useId();
  const params = useSearchParams();
  const router = useRouter();
  const pathname = usePathname();
  const { filters, dropped } = readLogFilters(params);
  const query = useLogQuery(project, filters);
  const rows = query.data?.pages.flatMap((page) => page.data) ?? [];
  // The email of a user picked here, to show instead of the ID (the address holds only the ID).
  const [userEmail, setUserEmail] = useState<string | null>(null);

  const apply = (next: Partial<LogFilters>) => {
    const merged = { ...filters, ...next };
    const search = new URLSearchParams({ project });
    for (const [name, value] of Object.entries(merged)) {
      if (value) {
        search.set(name, value);
      }
    }
    router.replace(`${pathname}?${search.toString()}`, { scroll: false });
  };

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Log"
      description="Every email of this project in the last 30 days, auth emails and sends alike, newest first. Errors are the mail server's own words."
    >
      <div className="flex flex-col gap-4">
        <div className="flex flex-wrap items-end gap-4">
          <SelectFilter
            label="Status"
            value={filters.status}
            options={logStatuses}
            labels={logStatusLabels}
            allLabel="Every status"
            onChange={(status) => apply({ status })}
          />
          <SelectFilter
            label="Source"
            value={filters.source}
            options={logSources}
            labels={logSourceLabels}
            allLabel="Every source"
            onChange={(source) => apply({ source })}
          />
        </div>
        <UserFilter
          project={project}
          user={filters.user_id}
          email={userEmail}
          onChange={(user, email) => {
            setUserEmail(email);
            apply({ user_id: user });
          }}
        />
        {filters.send_id && (
          <SendFilter
            project={project}
            send={filters.send_id as EmailSendId}
            onClear={() => apply({ send_id: null })}
          />
        )}
        {dropped.length > 0 && (
          <p
            role="status"
            className="rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink"
          >
            The page address had a filter the log cannot use (
            {dropped.join(", ")}), so it was left out.
          </p>
        )}

        {query.isPending ? (
          <TableSkeleton label="Loading the log" />
        ) : loadFailed(query) ? (
          <LoadError error={query.error} retry={() => void query.refetch()} />
        ) : rows.length === 0 ? (
          <EmptyState
            icon={Mail}
            title={
              Object.values(filters).some((v) => v !== null)
                ? "No email matches these filters"
                : "No email yet"
            }
          >
            {Object.values(filters).some((v) => v !== null)
              ? "Change or clear a filter to see more."
              : "Every email this project sends shows here."}
          </EmptyState>
        ) : (
          <div className="flex flex-col gap-3">
            <TableScroll label="Email log">
              <Table>
                <caption className="sr-only">
                  Emails of this project, newest first
                </caption>
                <TableHeader>
                  <TableRow className="hover:bg-transparent">
                    <TableHead scope="col">Time</TableHead>
                    <TableHead scope="col">Recipient</TableHead>
                    <TableHead scope="col">What</TableHead>
                    <TableHead scope="col">Status</TableHead>
                    <TableHead scope="col" className="text-right">
                      Attempts
                    </TableHead>
                  </TableRow>
                </TableHeader>
                <TableBody>
                  {rows.map((email) => (
                    <LogRows key={email.id} project={project} email={email} />
                  ))}
                </TableBody>
              </Table>
            </TableScroll>
            <LoadMore query={query} />
          </div>
        )}
      </div>
    </SettingsSection>
  );
}

function SelectFilter({
  label,
  value,
  options,
  labels,
  allLabel,
  onChange,
}: {
  label: string;
  value: string | null;
  options: readonly string[];
  labels: Record<string, string>;
  allLabel: string;
  onChange: (value: string | null) => void;
}) {
  const id = useId();
  return (
    <Field className="w-48">
      <FieldLabel htmlFor={id}>{label}</FieldLabel>
      <Select
        value={value ?? all}
        onValueChange={(next) => onChange(next === all ? null : next)}
      >
        <SelectTrigger id={id} className="w-full">
          <SelectValue />
        </SelectTrigger>
        <SelectContent>
          <SelectItem value={all}>{allLabel}</SelectItem>
          {options.map((option) => (
            <SelectItem key={option} value={option}>
              {labels[option] ?? option}
            </SelectItem>
          ))}
        </SelectContent>
      </Select>
    </Field>
  );
}

/** The user filter: a search by email through `auth_user.list`, as the Send tab's, and a way to clear it. */
function UserFilter({
  project,
  user,
  email,
  onChange,
}: {
  project: string;
  user: string | null;
  email: string | null;
  onChange: (user: string | null, email: string | null) => void;
}) {
  const id = useId();
  const [text, setText] = useState("");
  const [search, setSearch] = useState("");
  const results = useUserSearchQuery(project, search);
  const input = useRef<HTMLInputElement>(null);

  useEffect(() => {
    const timer = setTimeout(() => setSearch(text.trim()), 300);
    return () => clearTimeout(timer);
  }, [text]);

  if (user) {
    return (
      <div className="flex flex-wrap items-center gap-2 text-small text-ink">
        <span>
          Only emails to{" "}
          <span className="font-medium break-all">{email ?? user}</span>
        </span>
        <Button
          type="button"
          variant="secondary"
          size="sm"
          onClick={() => {
            onChange(null, null);
            setText("");
            setSearch("");
          }}
        >
          <X aria-hidden="true" />
          Clear user
        </Button>
      </div>
    );
  }

  const found = results.data?.data ?? [];
  return (
    <div className="flex max-w-md flex-col gap-2">
      <Field>
        <FieldLabel htmlFor={`${id}-user`}>User</FieldLabel>
        <Input
          ref={input}
          id={`${id}-user`}
          type="search"
          value={text}
          onChange={(event) => setText(event.target.value)}
          aria-describedby={`${id}-user-help`}
          autoComplete="off"
          spellCheck={false}
        />
        <FieldDescription id={`${id}-user-help`}>
          Type part of an address, then pick the user whose emails to show.
        </FieldDescription>
      </Field>
      <div aria-live="polite">
        {search === "" ? null : results.isPending ? (
          <p className="text-small text-ink-muted">Searching…</p>
        ) : results.isError ? (
          <LoadError
            error={results.error}
            retry={() => void results.refetch()}
          />
        ) : found.length === 0 ? (
          <p className="text-small text-ink-muted">No users match.</p>
        ) : (
          <ul
            aria-label="Matching users"
            className="flex max-h-60 flex-col gap-1 overflow-auto rounded-md border border-border p-2"
          >
            {found.map((u) => (
              <li key={u.id}>
                <Button
                  type="button"
                  variant="ghost"
                  size="sm"
                  className="h-auto w-full justify-start py-1 text-left break-all whitespace-normal"
                  onClick={() => onChange(u.id, u.email)}
                >
                  {u.email ?? u.id}
                </Button>
              </li>
            ))}
          </ul>
        )}
      </div>
    </div>
  );
}

/** The send filter "View log" sets: the send's subject and a way to clear it. */
function SendFilter({
  project,
  send,
  onClear,
}: {
  project: string;
  send: EmailSendId;
  onClear: () => void;
}) {
  const subject = useSendSubjectQuery(project, send);
  return (
    <div className="flex flex-wrap items-center gap-2 text-small text-ink">
      <span>
        Only the emails of the send{" "}
        <span className="font-medium">{subject.data ?? send}</span>
      </span>
      <Button type="button" variant="secondary" size="sm" onClick={onClear}>
        <X aria-hidden="true" />
        Clear send
      </Button>
    </div>
  );
}

function LogRows({ project, email }: { project: string; email: EmailMessage }) {
  const showError = email.error !== null && email.status !== "sent";
  return (
    <>
      <TableRow className={showError ? "border-b-0" : undefined}>
        <TableCell className="whitespace-nowrap text-ink-muted">
          <When value={email.created_at} />
        </TableCell>
        <TableCell className="font-mono text-small break-all">
          {email.to}
        </TableCell>
        <TableCell>
          {email.send_id ? (
            <SendSubject project={project} send={email.send_id} />
          ) : (
            (kindLabels[email.kind] ?? email.kind)
          )}
        </TableCell>
        <TableCell>
          <LogStatus status={email.status} attempts={email.attempts} />
        </TableCell>
        <TableCell className="text-right tabular-nums">
          {email.attempts}
        </TableCell>
      </TableRow>
      {showError && (
        <TableRow className="hover:bg-transparent">
          <TableCell colSpan={5} className="pt-0">
            <p className="text-small text-ink-muted">
              <span className="font-medium text-ink">
                {email.status === "failed" ? "Error: " : "Last error: "}
              </span>
              <code className="font-mono break-all">{email.error}</code>
            </p>
          </TableCell>
        </TableRow>
      )}
    </>
  );
}

/** A send's subject, read once per send; its ID until then or when it cannot be read. */
function SendSubject({
  project,
  send,
}: {
  project: string;
  send: EmailSendId;
}) {
  const subject = useSendSubjectQuery(project, send);
  return (
    <span className="block max-w-64 truncate" title={subject.data ?? send}>
      {subject.data ?? <span className="font-mono text-small">{send}</span>}
    </span>
  );
}

/** An email's status in words with an icon: Sent, Failed, Skipped, Queued or Retrying. */
function LogStatus({ status, attempts }: { status: string; attempts: number }) {
  const [Icon, tone, label] =
    status === "sent"
      ? [CircleCheck, "text-success", "Sent"]
      : status === "failed"
        ? [CircleX, "text-danger", "Failed"]
        : status === "skipped"
          ? [CircleSlash, "text-ink-muted", "Skipped"]
          : [Clock, "text-ink-muted", attempts === 0 ? "Queued" : "Retrying"];
  return (
    <span className="inline-flex items-center gap-1.5 whitespace-nowrap text-ink">
      <Icon aria-hidden="true" className={`size-4 ${tone}`} />
      {label}
    </span>
  );
}
