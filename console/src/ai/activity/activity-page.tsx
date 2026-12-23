import { LoadMore } from "@/components/load-more";
import { Activity, RefreshCw, SearchX } from "lucide-react";
import { useEffect, useId, useMemo, useRef, useState } from "react";
import type { AgentActivity, AgentToken } from "@orvano/management";

import { AiHeader } from "@/ai/ai-header";
import { ViaTag } from "@/components/audit/via-tag";
import { Page } from "@/components/page";
import { EmptyState } from "@/components/states/empty-state";
import { LoadError } from "@/components/states/load-error";
import { loadFailed } from "@/components/states/load-failed";
import { TableSkeleton } from "@/components/states/loading";
import { StatusRegion, useAnnounce } from "@/components/status-region";
import { Button } from "@/components/ui/button";
import { Field, FieldLabel } from "@/components/ui/field";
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
import { When } from "@/components/when";
import { Link, useRouter, useSearchParams } from "@/router/navigation";
import { pages } from "@/router/pages";
import { useGuardedProjectId } from "@/shell/project-guard";
import { projectHref } from "@/shell/project-id";

import { useActivityQuery, useAgentChoicesQuery } from "./activity";
import { ActivitySheet } from "./activity-sheet";
import {
  defaultFilters,
  filtersQuery,
  hasFilters,
  listParams,
  rangeLabels,
  rangeValues,
  readFilters,
  viaLabels,
  type ActivityFilters,
  type ActivityRange,
  type ActivityVia,
} from "./filters";

/**
 * `/console/project/ai/activity/` (spec 0080, AC-12 to AC-14): what agents changed in the project, newest first, with
 * the agent, via MCP or via API, the action and the target, filtered by agent, way in and time range in the address.
 */
export function ActivityPage() {
  const project = useGuardedProjectId();
  return (
    <Page width="full">
      <AiHeader project={project} />
      <StatusRegion>
        <Timeline project={project} />
      </StatusRegion>
    </Page>
  );
}

const allValue = "all";

function Timeline({ project }: { project: string }) {
  const router = useRouter();
  const params = useSearchParams();
  const announce = useAnnounce();
  const headingId = useId();
  const { filters, dropped } = useMemo(
    () => readFilters(new URLSearchParams(params.toString())),
    [params],
  );

  // The range is resolved from the browser clock when the list starts, and again on any filter change (a Back move
  // included) or Refresh; every Load more keeps it. A change from this page resolves it before it moves, so the old
  // filters never pair with a new anchor; a Back move catches up in the effect.
  const filterKey = JSON.stringify(filters);
  const [resolved, setResolved] = useState(() => ({
    key: filterKey,
    at: Date.now(),
  }));
  // The filters of a change this page made whose address move has not landed yet: until it does, the old address is
  // not a Back move, so the effect leaves the anchor alone.
  const pendingKey = useRef<string | null>(null);
  useEffect(() => {
    if (pendingKey.current !== null) {
      if (pendingKey.current !== filterKey) {
        return;
      }
      pendingKey.current = null;
    }
    if (resolved.key !== filterKey) {
      // The clock may only be read outside render; this runs once per address move this page did not make.
      // eslint-disable-next-line react-hooks/set-state-in-effect
      setResolved({ key: filterKey, at: Date.now() });
    }
  }, [filterKey, resolved.key]);
  // Until the anchor belongs to the filters in the address (the moment between a change and its address move, or a
  // Back move before the effect), nothing is asked: the old filters never pair with a new anchor.
  const query = listParams(filters, resolved.at);
  const list = useActivityQuery(project, query, resolved.key === filterKey);
  const entries = useMemo(
    () => list.data?.pages.flatMap((page) => page.data) ?? [],
    [list.data],
  );

  // The load totals, said once per change in the page's one status region.
  const total = entries.length;
  const more = list.hasNextPage;
  useEffect(() => {
    if (list.isSuccess && announce) {
      announce(
        total === 0
          ? "No agent activity."
          : `${total} ${total === 1 ? "change" : "changes"} shown${more ? ", more to load" : ""}.`,
      );
    }
  }, [announce, list.isSuccess, total, more]);

  const change = (next: ActivityFilters) => {
    const key = JSON.stringify(next);
    pendingKey.current = key;
    setResolved({ key, at: Date.now() });
    router.replace(pages.aiActivity.path + filtersQuery(project, next), {
      scroll: false,
    });
  };

  // The sheet: which row it shows, and the Details button to give focus back to.
  const [openId, setOpenId] = useState<string | null>(null);
  const opened = entries.find((entry) => entry.id === openId) ?? null;
  const buttons = useRef(new Map<string, HTMLButtonElement>());
  const lastOpened = useRef<string | null>(null);
  const returnFocus = (event: Event) => {
    event.preventDefault();
    const id = lastOpened.current;
    const button = id ? buttons.current.get(id) : undefined;
    if (button?.isConnected) {
      button.focus();
    } else {
      document.querySelector<HTMLElement>("main#main h1")?.focus();
    }
  };

  const filtered = hasFilters(filters);
  return (
    <section aria-labelledby={headingId} className="flex flex-col gap-4">
      <div className="flex flex-wrap items-end justify-between gap-4">
        <div className="flex min-w-0 flex-col gap-1">
          <h2 id={headingId} className="text-h2 text-ink">
            Agent activity
          </h2>
          <p className="text-body text-ink-muted">
            Every change an agent made in this project, newest first, and
            whether it came through MCP or straight to the API.
          </p>
        </div>
        <Button
          variant="secondary"
          onClick={() => setResolved({ key: filterKey, at: Date.now() })}
          disabled={list.isFetching}
        >
          <RefreshCw aria-hidden="true" data-icon="inline-start" />
          Refresh
        </Button>
      </div>

      {dropped.length > 0 && (
        <p className="rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink">
          {`The page address had a filter the page cannot use (${dropped.join(", ")}), so it was left out.`}
        </p>
      )}

      <FilterBar project={project} filters={filters} onChange={change} />

      {list.isPending ? (
        <TableSkeleton label="Loading agent activity" columns={5} rows={6} />
      ) : loadFailed(list) ? (
        <LoadError error={list.error} retry={() => void list.refetch()} />
      ) : entries.length === 0 ? (
        filtered ? (
          <EmptyState
            icon={SearchX}
            title="No agent activity matches these filters."
            action={
              <Button
                variant="secondary"
                onClick={() => change(defaultFilters)}
              >
                Clear filters
              </Button>
            }
          >
            Try another agent, way in or a longer time range.
          </EmptyState>
        ) : (
          <EmptyState
            icon={Activity}
            title="No agent activity"
            action={
              <Button asChild>
                <Link href={projectHref(pages.aiSetup.path, project)}>
                  Connect your AI
                </Link>
              </Button>
            }
          >
            Changes agents make in this project show here.
          </EmptyState>
        )
      ) : (
        <>
          <TableScroll label="Agent activity">
            <Table>
              <caption className="sr-only">
                Changes agents made in this project, newest first
              </caption>
              <TableHeader>
                <TableRow>
                  <TableHead scope="col">When</TableHead>
                  <TableHead scope="col">Agent</TableHead>
                  <TableHead scope="col">Action</TableHead>
                  <TableHead scope="col">Target</TableHead>
                  <TableHead scope="col">
                    <span className="sr-only">Details</span>
                  </TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {entries.map((entry) => (
                  <ActivityRow
                    key={entry.id}
                    entry={entry}
                    selected={entry.id === openId}
                    buttonRef={(button) => {
                      if (button) {
                        buttons.current.set(entry.id, button);
                      } else {
                        buttons.current.delete(entry.id);
                      }
                    }}
                    onOpen={() => {
                      lastOpened.current = entry.id;
                      setOpenId(entry.id);
                    }}
                  />
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          <LoadMore query={list} />
        </>
      )}

      <ActivitySheet
        project={project}
        entry={opened}
        onClose={() => setOpenId(null)}
        onCloseAutoFocus={returnFocus}
      />
    </section>
  );
}

function ActivityRow({
  entry,
  selected,
  buttonRef,
  onOpen,
}: {
  entry: AgentActivity;
  selected: boolean;
  buttonRef: (button: HTMLButtonElement | null) => void;
  onOpen: () => void;
}) {
  const target = entry.target.id
    ? `${entry.target.type} ${entry.target.id}`
    : entry.target.type;
  return (
    <TableRow data-state={selected ? "selected" : undefined}>
      <TableCell className="whitespace-nowrap text-ink-muted tabular-nums">
        <When value={entry.occurred_at} />
      </TableCell>
      <TableCell className="max-w-64">
        <span className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1">
          <span
            className="max-w-full truncate text-ink"
            title={entry.agent.name ?? entry.agent.id}
          >
            {entry.agent.name ?? (
              <span className="font-mono text-mono-small">
                {entry.agent.id}
              </span>
            )}
          </span>
          <ViaTag mcpTool={entry.mcp_tool} />
        </span>
      </TableCell>
      <TableCell className="font-mono text-mono-small text-ink">
        {entry.action}
      </TableCell>
      <TableCell className="max-w-64">
        <span
          className="block truncate font-mono text-mono-small text-ink"
          title={target}
        >
          {target}
        </span>
      </TableCell>
      <TableCell className="text-right">
        <Button ref={buttonRef} variant="ghost" size="sm" onClick={onOpen}>
          Details
          <span className="sr-only"> of {entry.action}</span>
        </Button>
      </TableCell>
    </TableRow>
  );
}

function FilterBar({
  project,
  filters,
  onChange,
}: {
  project: string;
  filters: ActivityFilters;
  onChange: (next: ActivityFilters) => void;
}) {
  const choices = useAgentChoicesQuery(project);
  const tokens: AgentToken[] = choices.data ?? [];
  const agentChoices = [
    { value: allValue, label: "All agents" },
    ...tokens.map((token) => ({ value: token.id, label: token.name })),
  ];
  // An ID the list does not hold (an older token, another project's) still shows as its own choice.
  if (filters.agent && !tokens.some((token) => token.id === filters.agent)) {
    agentChoices.push({ value: filters.agent, label: filters.agent });
  }
  return (
    <div className="flex flex-wrap items-end gap-3">
      {choices.isError && (
        <div className="w-full">
          <LoadError
            compact
            error={choices.error}
            retry={() => void choices.refetch()}
          />
        </div>
      )}
      <FilterSelect
        label="Agent"
        value={filters.agent ?? allValue}
        choices={agentChoices}
        onChange={(value) =>
          onChange({
            ...filters,
            agent:
              value === allValue
                ? null
                : (tokens.find((token) => token.id === value)?.id ??
                  filters.agent),
          })
        }
      />
      <FilterSelect
        label="Way in"
        value={filters.via ?? allValue}
        choices={[
          { value: allValue, label: viaLabels.all },
          { value: "mcp", label: viaLabels.mcp },
          { value: "api", label: viaLabels.api },
        ]}
        onChange={(value) =>
          onChange({
            ...filters,
            via: value === allValue ? null : (value as ActivityVia),
          })
        }
      />
      <FilterSelect
        label="Time range"
        value={filters.range}
        choices={rangeValues.map((range) => ({
          value: range,
          label: rangeLabels[range],
        }))}
        onChange={(value) =>
          onChange({ ...filters, range: value as ActivityRange })
        }
      />
    </div>
  );
}

function FilterSelect({
  label,
  value,
  choices,
  onChange,
}: {
  label: string;
  value: string;
  choices: readonly { value: string; label: string }[];
  onChange: (value: string) => void;
}) {
  const id = useId();
  return (
    <Field className="w-56">
      <FieldLabel htmlFor={id}>{label}</FieldLabel>
      <Select value={value} onValueChange={onChange}>
        <SelectTrigger id={id} className="w-full">
          <SelectValue />
        </SelectTrigger>
        <SelectContent>
          {choices.map((choice) => (
            <SelectItem key={choice.value} value={choice.value}>
              {choice.label}
            </SelectItem>
          ))}
        </SelectContent>
      </Select>
    </Field>
  );
}
