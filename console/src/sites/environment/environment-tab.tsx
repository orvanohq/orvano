import { Loader2, Plus, Trash2 } from "lucide-react";
import { useEffect, useId, useRef, useState } from "react";

import type { Site, SiteEnvVars } from "@orvano/management";

import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Textarea } from "@/components/ui/textarea";
import { LeaveGuard } from "@/email/leave-guard";
import { ProblemAlert } from "@/functions/problem-alert";
import { Link } from "@/router/navigation";
import { functionSecretsPage } from "@/shell/nav";
import { projectHref } from "@/shell/project-id";

import { StatusLine } from "../parts";
import { SitePage, type SiteTabProps } from "../site-page";
import { updateSite, useSiteSaved } from "../sites";

/** The server's environment rules (spec 0076, AC-3). */
const envName = /^[A-Z][A-Z0-9_]{0,63}$/;
const maxValueBytes = 4_096;
const maxNames = 100;

/** The Environment tab (spec 0090, AC-9): Production and Preview, each saved on its own. */
export function EnvironmentTab() {
  return (
    <SitePage readOnlyNote="You can read the environment. Developers and admins change it.">
      {(props) => <Environment key={props.site.id} {...props} />}
    </SitePage>
  );
}

type Which = "env_production" | "env_preview";

function Environment({ project, site, canChange }: SiteTabProps) {
  const [dirty, setDirty] = useState<Record<Which, boolean>>({
    env_production: false,
    env_preview: false,
  });
  const mark = (which: Which) => (next: boolean) =>
    setDirty((prev) =>
      prev[which] === next ? prev : { ...prev, [which]: next },
    );

  return (
    <div className="flex flex-col gap-6">
      <p className="max-w-3xl text-small text-ink-muted">
        A static site serves these values to every visitor at{" "}
        <code className="font-mono text-mono-small text-ink">
          /__orvano/env.js
        </code>
        , so never put a secret here. A Next.js server reads them from{" "}
        <code className="font-mono text-mono-small text-ink">process.env</code>.
        Keep secret values in the project&apos;s{" "}
        <Link
          href={projectHref(functionSecretsPage.route, project)}
          className="text-brand-ink underline underline-offset-2"
        >
          Secrets
        </Link>
        , which Next.js sites also receive.
      </p>
      <EnvForm
        project={project}
        site={site}
        which="env_production"
        title="Production"
        description="Used by the production deployment."
        canChange={canChange}
        onDirty={mark("env_production")}
      />
      <EnvForm
        project={project}
        site={site}
        which="env_preview"
        title="Preview"
        description="Used by every preview address and every deployment that is not on production."
        canChange={canChange}
        onDirty={mark("env_preview")}
      />
      <LeaveGuard
        dirty={dirty.env_production || dirty.env_preview}
        description="The environment has changes you have not saved. Leaving discards them."
      />
    </div>
  );
}

type Row = { key: number; name: string; value: string };

/** Each row's own key, unique across the page (a row keeps its key while its name changes). */
let rowKeys = 0;
const next = () => ++rowKeys;

/** A stored map as rows; a value that is not text (withheld or odd) reads as "". */
function rowsOf(vars: SiteEnvVars, next: () => number): Row[] {
  return Object.entries(vars).map(([name, value]) => ({
    key: next(),
    name,
    value: typeof value === "string" ? value : "",
  }));
}

/** Rows as the map the server stores, to compare and to save. */
function mapOf(rows: readonly Row[]): Record<string, string> {
  const map: Record<string, string> = {};
  for (const row of rows) {
    map[row.name] = row.value;
  }
  return map;
}

function same(a: Record<string, string>, b: SiteEnvVars): boolean {
  const keys = Object.keys(a);
  return (
    keys.length === Object.keys(b).length &&
    keys.every((k) => k in b && b[k] === a[k])
  );
}

/** What is wrong with a row's name, as typed. */
function nameError(row: Row, rows: readonly Row[]): string | null {
  if (row.name === "") {
    return "Enter a name.";
  }
  if (!envName.test(row.name)) {
    return "Use capital letters, digits and _, starting with a letter, at most 64.";
  }
  if (row.name.startsWith("ORVANO_")) {
    return "Names starting with ORVANO_ are Orvano's own.";
  }
  if (rows.some((other) => other.key !== row.key && other.name === row.name)) {
    return "This name is already in the list.";
  }
  return null;
}

function valueError(row: Row): string | null {
  return new TextEncoder().encode(row.value).length > maxValueBytes
    ? "Use at most 4 KiB."
    : null;
}

function EnvForm({
  project,
  site,
  which,
  title,
  description,
  canChange,
  onDirty,
}: {
  project: string;
  site: Site;
  which: Which;
  title: string;
  description: string;
  canChange: boolean;
  onDirty: (dirty: boolean) => void;
}) {
  const id = useId();
  const saved = useSiteSaved(project, site.name);
  const stored = site[which];
  const [rows, setRows] = useState<Row[]>(() => rowsOf(stored, next));
  const [touched, setTouched] = useState<ReadonlySet<number>>(new Set());
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [status, setStatus] = useState("");
  const [tried, setTried] = useState(false);
  const addButton = useRef<HTMLButtonElement>(null);
  const form = useRef<HTMLFormElement>(null);

  const map = mapOf(rows);
  const dirty = !same(map, stored) || rows.length !== Object.keys(map).length;
  // Tell the tab, so its one leave guard (a router holds one blocker) knows.
  const report = useRef(onDirty);
  useEffect(() => {
    report.current = onDirty;
  });
  useEffect(() => {
    report.current(dirty);
  }, [dirty]);

  const invalid = rows.some(
    (row) => nameError(row, rows) !== null || valueError(row) !== null,
  );
  const tooMany = rows.length > maxNames;

  const change = (key: number, patch: Partial<Row>) => {
    setStatus("");
    setRows((prev) =>
      prev.map((r) => (r.key === key ? { ...r, ...patch } : r)),
    );
    setTouched((prev) => new Set(prev).add(key));
  };

  const add = () => {
    const key = next();
    setRows((prev) => [...prev, { key, name: "", value: "" }]);
    setStatus("");
    requestAnimationFrame(() =>
      document.getElementById(`${id}-name-${key}`)?.focus(),
    );
  };

  const remove = (key: number) => {
    const at = rows.findIndex((r) => r.key === key);
    const rest = rows.filter((r) => r.key !== key);
    setRows(rest);
    setStatus("");
    const focusTo = rest[Math.min(at, rest.length - 1)];
    requestAnimationFrame(() =>
      focusTo
        ? document.getElementById(`${id}-name-${focusTo.key}`)?.focus()
        : addButton.current?.focus(),
    );
  };

  const save = async () => {
    setTried(true);
    if (invalid || tooMany) {
      form.current?.querySelector<HTMLElement>("[aria-invalid=true]")?.focus();
      return;
    }
    setSaving(true);
    setError(null);
    setStatus("");
    try {
      const answer = await updateSite(project, site.name, { [which]: map });
      saved(answer);
      setRows(rowsOf(answer[which], next));
      setTouched(new Set());
      setTried(false);
      setStatus(`${title} environment saved.`);
    } catch (failure) {
      setError(failure);
    } finally {
      setSaving(false);
    }
  };

  return (
    <section
      aria-labelledby={`${id}-heading`}
      className="flex flex-col gap-3 rounded-lg border border-border bg-surface p-4"
    >
      <div className="flex flex-col gap-0.5">
        <h2 id={`${id}-heading`} className="text-h2 text-ink">
          {title}
        </h2>
        <p className="text-small text-ink-muted">{description}</p>
      </div>
      <form
        ref={form}
        noValidate
        className="flex flex-col gap-3"
        onSubmit={(event) => {
          event.preventDefault();
          void save();
        }}
      >
        {rows.length === 0 ? (
          <p className="text-small text-ink-muted">No variables.</p>
        ) : (
          <ul className="flex flex-col gap-3" aria-label={`${title} variables`}>
            {rows.map((row, index) => {
              const showErrors = tried || touched.has(row.key);
              const nameProblem = showErrors ? nameError(row, rows) : null;
              const valueProblem = valueError(row);
              return (
                <li
                  key={row.key}
                  className="grid gap-2 sm:grid-cols-[minmax(0,16rem)_minmax(0,1fr)_auto] sm:items-start"
                >
                  <div className="flex flex-col gap-1">
                    <Label htmlFor={`${id}-name-${row.key}`}>
                      Name {index + 1}
                    </Label>
                    <Input
                      id={`${id}-name-${row.key}`}
                      value={row.name}
                      readOnly={!canChange}
                      disabled={saving}
                      autoComplete="off"
                      spellCheck={false}
                      className="font-mono"
                      aria-invalid={nameProblem ? true : undefined}
                      aria-describedby={`${id}-name-${row.key}-error`}
                      onChange={(event) =>
                        change(row.key, { name: event.target.value })
                      }
                    />
                    <p
                      id={`${id}-name-${row.key}-error`}
                      className="text-small text-danger-ink empty:hidden"
                    >
                      {nameProblem}
                    </p>
                  </div>
                  <div className="flex flex-col gap-1">
                    <Label htmlFor={`${id}-value-${row.key}`}>
                      Value {index + 1}
                    </Label>
                    <Textarea
                      id={`${id}-value-${row.key}`}
                      value={row.value}
                      readOnly={!canChange}
                      disabled={saving}
                      rows={1}
                      autoComplete="off"
                      spellCheck={false}
                      className="min-h-9 font-mono"
                      aria-invalid={valueProblem ? true : undefined}
                      aria-describedby={`${id}-value-${row.key}-error`}
                      onChange={(event) =>
                        change(row.key, { value: event.target.value })
                      }
                    />
                    <p
                      id={`${id}-value-${row.key}-error`}
                      className="text-small text-danger-ink empty:hidden"
                    >
                      {valueProblem}
                    </p>
                  </div>
                  {canChange && (
                    <Button
                      type="button"
                      variant="ghost"
                      size="icon"
                      className="sm:mt-6"
                      aria-label={`Remove ${row.name || `variable ${index + 1}`}`}
                      disabled={saving}
                      onClick={() => remove(row.key)}
                    >
                      <Trash2 aria-hidden="true" />
                    </Button>
                  )}
                </li>
              );
            })}
          </ul>
        )}
        {tooMany && (
          <p role="alert" className="text-small text-danger-ink">
            A site takes at most {maxNames} names here; remove{" "}
            {rows.length - maxNames}.
          </p>
        )}
        <StatusLine text={status} />
        <ProblemAlert error={error} />
        {canChange && (
          <div className="flex flex-wrap gap-2">
            <Button
              ref={addButton}
              type="button"
              variant="secondary"
              disabled={saving}
              onClick={add}
            >
              <Plus aria-hidden="true" data-icon="inline-start" />
              Add variable
            </Button>
            <Button type="submit" disabled={saving || !dirty}>
              {saving && (
                <Loader2 aria-hidden="true" className="animate-spin" />
              )}
              Save {title.toLowerCase()}
            </Button>
          </div>
        )}
      </form>
    </section>
  );
}
