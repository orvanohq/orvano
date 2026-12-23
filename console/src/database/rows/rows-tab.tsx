import { useQueryClient } from "@tanstack/react-query";
import { CheckCircle2, Rows3, SearchX, X } from "lucide-react";
import { Link, useRouter, useSearchParams } from "@/router/navigation";
import { OrvanoApiError } from "orvano";
import {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type RefObject,
} from "react";

import type { ColumnModel, Schema, TableModel } from "@orvano/management";

import { EmptyState } from "@/components/states/empty-state";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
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
import { cn } from "@/lib/utils";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadError } from "@/components/states/load-error";
import { databaseNav } from "@/shell/nav";

import { problemWords } from "../field-errors";
import { focusHeading } from "../review/use-migration-flow";
import { tableHref } from "../routes";
import { schemaKey } from "../schema";
import { formatCount, statsKey } from "../stats";

import { CellValue } from "./cells";
import { deleteRows, type DeleteReport } from "./delete-rows";
import {
  chipText,
  filterText,
  maxConditions,
  parseFilter,
  parseSort,
  sortText,
  type Condition,
  type SortKey,
} from "./filter";
import { FilterPopover, SortPopover } from "./filter-popover";
import { RowSheet, type RowChange, type SheetMode } from "./row-sheet";
import {
  defaultPageSize,
  gridColumns,
  gridSelect,
  fileDeleteNote,
  kindOf,
  pageSizes,
  rowId,
  rowsKey,
  typeLabel,
  useRowCount,
  useRowsPage,
  type GridSelect,
} from "./rows";

/** The Rows tab's viewer note (AC-18). */
export const rowsReadOnlyNote =
  "You have read access. Developers and admins change rows and the schema.";

const filterDropped =
  "The filter in the address could not be read and was cleared.";
const sortDropped =
  "The sort in the address could not be read and was cleared.";
const cursorReset =
  "The rows changed, so the grid went back to the first page.";

/** Where focus goes when the sheet closes (AC-10 to AC-12). */
type FocusAfter =
  { kind: "insert" } | { kind: "row"; id: string } | { kind: "heading" };

/** The page's outcome messages: a polite notice, or a delete report with failures (AC-16). */
type Outcome =
  | { kind: "notice"; text: string }
  | { kind: "report"; report: DeleteReport; total: number };

const plural = (n: number, word: string) =>
  `${formatCount(n)} ${word}${n === 1 ? "" : "s"}`;

/**
 * The Rows tab (spec 0037): the toolbar (filter chips, "+ Filter", Sort, the range), the members' bypass note, the grid
 * and the row sheet. `filter`, `sort` and the open `row` live in the address; the grid below is remounted by table,
 * filter, sort and page size, which clears its cursor stack and selection.
 */
export function RowsTab({
  project,
  database,
  schema,
  table,
  canChange,
  insertKey,
  onInsertClose,
  onInsert,
  insertButton,
}: {
  project: string;
  /** The open database (spec 0094, AC-26). */
  database: string;
  schema: Schema;
  table: TableModel;
  canChange: boolean;
  /** Set while the insert sheet is open, a new number each time it opens. */
  insertKey: number | null;
  onInsertClose: () => void;
  onInsert: () => void;
  insertButton: RefObject<HTMLButtonElement | null>;
}) {
  const router = useRouter();
  const params = useSearchParams();
  const client = useQueryClient();
  const filter = params.get("filter") ?? "";
  const sort = params.get("sort") ?? "";
  const openRow = params.get("row");

  const conditions = useMemo(
    () => (filter === "" ? [] : parseFilter(filter)),
    [filter],
  );
  const sortKeys = useMemo(() => (sort === "" ? [] : parseSort(sort)), [sort]);
  const columns = useMemo(() => gridColumns(table), [table]);
  const grid = useMemo(() => gridSelect(schema, table), [schema, table]);

  const [size, setSize] = useState<number>(defaultPageSize);
  const [changeVersion, setChangeVersion] = useState(0);
  const [outcome, setOutcome] = useState<Outcome | null>(null);
  const [range, setRange] = useState("");
  const [labels, setLabels] = useState<Map<string, string>>(new Map());
  const openers = useRef(new Map<string, HTMLButtonElement>());
  const focusAfter = useRef<FocusAfter>({ kind: "heading" });

  /** Moves to the same page with some of `filter`, `sort` and `row` changed (`null` removes one). */
  const navigate = useCallback(
    (
      changes: {
        filter?: string | null;
        sort?: string | null;
        row?: string | null;
      },
      how: "push" | "replace",
    ) => {
      const next = new URLSearchParams(params.toString());
      for (const [name, value] of Object.entries(changes)) {
        if (value === undefined) {
          continue;
        }
        if (value === null || value === "") {
          next.delete(name);
        } else {
          next.set(name, value);
        }
      }
      const href = `${databaseNav.rows.route}?${next.toString()}`;
      if (how === "push") {
        router.push(href, { scroll: false });
      } else {
        router.replace(href, { scroll: false });
      }
    },
    [params, router],
  );

  // A filter or sort in the address that does not parse is dropped without a history entry (AC-8, AC-9).
  useEffect(() => {
    if (conditions !== null && sortKeys !== null) {
      return;
    }
    navigate(
      {
        filter: conditions === null ? null : undefined,
        sort: sortKeys === null ? null : undefined,
      },
      "replace",
    );
    // The address is outside React state: say why it changed.
    // eslint-disable-next-line react-hooks/set-state-in-effect
    setOutcome({
      kind: "notice",
      text: conditions === null ? filterDropped : sortDropped,
    });
  }, [conditions, sortKeys, navigate]);

  const setConditions = (next: Condition[]) =>
    navigate({ filter: filterText(next) }, "push");

  const changed = (change: RowChange, id: string) => {
    void client.invalidateQueries({
      queryKey: rowsKey(project, database, table.name),
    });
    void client.invalidateQueries({ queryKey: statsKey(project, database) });
    setChangeVersion((v) => v + 1);
    if (change === "inserted") {
      setOutcome({ kind: "notice", text: "Row inserted." });
      focusAfter.current = { kind: "insert" };
      onInsertClose();
    } else {
      setOutcome({
        kind: "notice",
        text: change === "saved" ? "Row saved." : "Row deleted.",
      });
      focusAfter.current =
        change === "saved" ? { kind: "row", id } : { kind: "heading" };
      navigate({ row: null }, "replace");
    }
  };

  const mode: SheetMode = openRow
    ? { kind: "row", id: openRow }
    : insertKey !== null
      ? { kind: "insert", key: insertKey }
      : { kind: "closed" };

  const validConditions = conditions ?? [];
  const validSort = sortKeys ?? [];
  const sending = {
    filter: conditions === null ? "" : filter,
    sort: sortKeys === null ? "" : sort,
  };

  return (
    <div className="flex flex-col gap-3">
      <div role="status" aria-live="polite" className="empty:hidden">
        {outcome?.kind === "notice" && (
          <p className="flex items-center gap-2 rounded-md border border-success bg-success-subtle px-3 py-2 text-small text-ink">
            <CheckCircle2 aria-hidden="true" className="size-4 shrink-0" />
            {outcome.text}
          </p>
        )}
        {outcome?.kind === "report" && outcome.report.failed.length === 0 && (
          <p className="flex items-center gap-2 rounded-md border border-success bg-success-subtle px-3 py-2 text-small text-ink">
            <CheckCircle2 aria-hidden="true" className="size-4 shrink-0" />
            Deleted {plural(outcome.report.deleted, "row")}.
          </p>
        )}
      </div>
      <div role="alert" className="empty:hidden">
        {outcome?.kind === "report" && outcome.report.failed.length > 0 && (
          <div className="flex items-start gap-3 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink">
            <div className="flex min-w-0 flex-1 flex-col gap-1">
              <p className="font-semibold">
                Deleted {formatCount(outcome.report.deleted)} of{" "}
                {plural(outcome.total, "row")}.
              </p>
              <ul className="ml-4 list-disc">
                {outcome.report.failed.map((f) => (
                  <li key={f.id}>
                    <span className="font-mono text-mono-small">{f.id}</span>:{" "}
                    {f.reason}
                  </li>
                ))}
              </ul>
            </div>
            <Button
              variant="ghost"
              size="icon-sm"
              aria-label="Dismiss"
              onClick={() => setOutcome(null)}
            >
              <X aria-hidden="true" />
            </Button>
          </div>
        )}
      </div>

      <div className="flex flex-wrap items-center gap-2">
        <ul
          aria-label="Filters"
          className="flex flex-wrap items-center gap-2 empty:hidden"
        >
          {validConditions.map((condition, i) => {
            const words = chipText(condition, columns, labels);
            return (
              <li
                key={`${i}-${words}`}
                className="inline-flex h-8 items-center gap-1 rounded-md border border-border bg-surface-subtle pr-1 pl-2.5 text-small text-ink"
              >
                <span className="max-w-64 truncate">{words}</span>
                <Button
                  variant="ghost"
                  size="icon-sm"
                  className="size-6"
                  aria-label={`Remove filter ${words}`}
                  onClick={() =>
                    setConditions(validConditions.filter((_, j) => j !== i))
                  }
                >
                  <X aria-hidden="true" />
                </Button>
              </li>
            );
          })}
        </ul>
        <FilterPopover
          key={table.name}
          project={project}
          schema={schema}
          columns={columns}
          conditions={validConditions}
          onAdd={(condition, label) => {
            if (label) {
              setLabels((map) =>
                new Map(map).set(
                  `${condition.column}:${condition.values[0]}`,
                  label,
                ),
              );
            }
            setConditions([...validConditions, condition]);
          }}
        />
        {validConditions.length >= maxConditions && (
          <span className="text-caption text-ink-muted">
            At most {maxConditions} filters.
          </span>
        )}
        {validConditions.length > 0 && (
          <Button
            variant="ghost"
            size="sm"
            onClick={() => navigate({ filter: null }, "push")}
          >
            Clear filters
          </Button>
        )}
        <SortPopover
          columns={columns}
          keys={validSort}
          onSort={(key: SortKey | null) =>
            navigate({ sort: key ? sortText([key]) : null }, "push")
          }
        />
        <p className="ml-auto text-small text-ink-muted tabular-nums">
          {range}
        </p>
      </div>

      <p className="text-small text-ink-muted">
        You see every row. Project members skip this table&apos;s rules; app
        users see only what{" "}
        <Link
          href={tableHref(
            databaseNav.permissions.route,
            project,
            database,
            table.name,
          )}
          className="rounded-sm text-brand-ink underline underline-offset-4 outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
        >
          the Permissions tab
        </Link>{" "}
        allows.
      </p>

      <RowsGrid
        key={`${database}|${table.name}|${sending.filter}|${sending.sort}|${size}`}
        project={project}
        database={database}
        table={table}
        columns={columns}
        grid={grid}
        filter={sending.filter}
        sort={sending.sort}
        sortKeys={validSort}
        size={size}
        onSize={setSize}
        canChange={canChange}
        changeVersion={changeVersion}
        openers={openers}
        openId={openRow}
        onOpen={(id) => {
          focusAfter.current = { kind: "row", id };
          navigate({ row: id }, "push");
        }}
        onRange={setRange}
        onNotice={(text) => setOutcome({ kind: "notice", text })}
        onDeleted={(report, total) => {
          void client.invalidateQueries({
            queryKey: rowsKey(project, database, table.name),
          });
          void client.invalidateQueries({
            queryKey: statsKey(project, database),
          });
          setChangeVersion((v) => v + 1);
          setOutcome({ kind: "report", report, total });
        }}
        onInsert={onInsert}
        onClearFilters={() => navigate({ filter: null }, "push")}
        onClearAll={() => navigate({ filter: null, sort: null }, "push")}
      />

      <RowSheet
        project={project}
        schema={schema}
        table={table}
        grid={grid}
        mode={mode}
        canChange={canChange}
        onClose={() => {
          if (mode.kind === "insert") {
            focusAfter.current = { kind: "insert" };
            onInsertClose();
          } else if (mode.kind === "row") {
            focusAfter.current = { kind: "row", id: mode.id };
            navigate({ row: null }, "replace");
          }
        }}
        onChanged={changed}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          const after = focusAfter.current;
          if (after.kind === "insert" && insertButton.current) {
            insertButton.current.focus();
          } else if (
            after.kind === "row" &&
            openers.current.get(after.id)?.isConnected
          ) {
            openers.current.get(after.id)?.focus();
          } else {
            focusHeading();
          }
        }}
      />
    </div>
  );
}

/** The ID cell's button and the row's checkbox are the only controls in a row; a click elsewhere opens the row. */
function RowsGrid({
  project,
  database,
  table,
  columns,
  grid,
  filter,
  sort,
  sortKeys,
  size,
  onSize,
  canChange,
  changeVersion,
  openers,
  openId,
  onOpen,
  onRange,
  onNotice,
  onDeleted,
  onInsert,
  onClearFilters,
  onClearAll,
}: {
  project: string;
  database: string;
  table: TableModel;
  columns: ColumnModel[];
  grid: GridSelect;
  filter: string;
  sort: string;
  sortKeys: SortKey[];
  size: number;
  onSize: (size: number) => void;
  canChange: boolean;
  changeVersion: number;
  openers: RefObject<Map<string, HTMLButtonElement>>;
  openId: string | null;
  onOpen: (id: string) => void;
  onRange: (text: string) => void;
  onNotice: (text: string) => void;
  onDeleted: (report: DeleteReport, total: number) => void;
  onInsert: () => void;
  onClearFilters: () => void;
  onClearAll: () => void;
}) {
  const client = useQueryClient();
  const [stack, setStack] = useState<(string | undefined)[]>([undefined]);
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [announce, setAnnounce] = useState("");
  const [confirming, setConfirming] = useState(false);
  const [progress, setProgress] = useState<number | null>(null);
  const [seenVersion, setSeenVersion] = useState(changeVersion);
  const [resets, setResets] = useState(0);
  const paged = useRef(false);
  const backedFor = useRef(0);
  const schemaRetried = useRef(false);

  const list = useRowsPage(project, database, table.name, {
    select: grid.select,
    limit: size,
    filter,
    sort,
    cursor: stack[stack.length - 1],
    depth: stack.length,
  });
  const count = useRowCount(project, database, table.name, filter);
  const rows = useMemo(() => list.data?.page.data ?? [], [list.data]);
  const depth = list.data?.depth ?? stack.length;
  const start = (depth - 1) * size + 1;
  const end = start + rows.length - 1;
  const rangeText = !list.data
    ? ""
    : rows.length === 0
      ? "0 rows"
      : count.data
        ? `${formatCount(start)}–${formatCount(end)} of ${plural(count.data.count, "row")}`
        : `Rows ${formatCount(start)}–${formatCount(end)}`;

  useEffect(() => onRange(rangeText), [rangeText, onRange]);
  useEffect(() => {
    if (paged.current && list.data && !list.isPlaceholderData) {
      paged.current = false;
      setAnnounce(rangeText);
    }
  }, [list.data, list.isPlaceholderData, rangeText]);

  // Every row change refetches the page: the selection is cleared (AC-16).
  if (seenVersion !== changeVersion) {
    setSeenVersion(changeVersion);
    setSelected(new Set());
  }

  // A change that empties a page past the first goes back one page, once per change (AC-7).
  useEffect(() => {
    if (
      changeVersion > 0 &&
      backedFor.current !== changeVersion &&
      list.data &&
      !list.isPlaceholderData &&
      !list.isFetching &&
      rows.length === 0 &&
      stack.length > 1
    ) {
      backedFor.current = changeVersion;
      setStack((s) => s.slice(0, -1));
    }
  }, [
    changeVersion,
    list.data,
    list.isPlaceholderData,
    list.isFetching,
    rows.length,
    stack.length,
  ]);

  const error = list.error instanceof OrvanoApiError ? list.error : null;
  // A cursor the schema made stale starts again at the first page (AC-7).
  if (error?.code === "pagination.cursor_invalid" && stack.length > 1) {
    setStack([undefined]);
    setResets((n) => n + 1);
  }
  useEffect(() => {
    if (resets > 0) {
      onNotice(cursorReset);
    }
  }, [resets, onNotice]);
  // A changed schema is read again once, with the rows (AC-17).
  const { refetch } = list;
  useEffect(() => {
    if (error?.code === "db.schema_changed" && !schemaRetried.current) {
      schemaRetried.current = true;
      void client.invalidateQueries({
        queryKey: schemaKey(project, database),
      });
      void refetch();
    }
  }, [error, client, project, database, refetch]);

  const nextCursor = list.data?.page.next_cursor ?? null;
  const nextOff = !nextCursor || list.isPlaceholderData;
  const previousOff = stack.length === 1;
  const go = (next: (string | undefined)[]) => {
    paged.current = true;
    setSelected(new Set());
    setStack(next);
  };

  const ids = rows.map(rowId);
  const chosen = ids.filter((id) => selected.has(id));
  const allChosen = ids.length > 0 && chosen.length === ids.length;
  const firstSort = sortKeys[0];

  if (list.isError && !list.data) {
    return (
      <GridError
        error={list.error}
        retry={() => void list.refetch()}
        onClearAll={onClearAll}
      />
    );
  }

  if (list.data && rows.length === 0 && stack.length === 1) {
    return filter ? (
      <EmptyState
        icon={SearchX}
        title="No rows match"
        action={
          <Button variant="secondary" onClick={onClearFilters}>
            Clear filters
          </Button>
        }
      >
        No row of {table.name} matches these filters.
      </EmptyState>
    ) : (
      <EmptyState
        icon={Rows3}
        title="No rows yet"
        action={
          canChange ? (
            <Button variant="secondary" onClick={onInsert}>
              Insert row
            </Button>
          ) : undefined
        }
      >
        {table.name} has no rows. Rows come from your app, the API or the
        console.
      </EmptyState>
    );
  }

  return (
    <div className="flex flex-col gap-3">
      {canChange && chosen.length > 0 && (
        <div className="flex items-center gap-2 rounded-md border border-border bg-surface-subtle px-3 py-1.5 text-small text-ink">
          <span className="flex-1">{formatCount(chosen.length)} selected</span>
          <Button
            variant="destructive"
            size="sm"
            onClick={() => setConfirming(true)}
          >
            Delete
          </Button>
          <Button
            variant="ghost"
            size="sm"
            onClick={() => setSelected(new Set())}
          >
            Clear selection
          </Button>
        </div>
      )}
      <TableScroll
        label={`Rows of ${table.name}`}
        className="max-h-[calc(100svh-22rem)] min-h-48"
      >
        <Table aria-busy={list.isPending || list.isPlaceholderData}>
          <caption className="sr-only">Rows of {table.name}</caption>
          <TableHeader>
            <TableRow className="hover:bg-transparent">
              {canChange && (
                <TableHead scope="col" className="w-10">
                  <Checkbox
                    aria-label="Select all rows on this page"
                    disabled={ids.length === 0}
                    checked={
                      allChosen
                        ? true
                        : chosen.length > 0
                          ? "indeterminate"
                          : false
                    }
                    onCheckedChange={(checked) =>
                      setSelected(checked === true ? new Set(ids) : new Set())
                    }
                  />
                </TableHead>
              )}
              {columns.map((column) => {
                const numeric = ["integer", "decimal"].includes(kindOf(column));
                const sorted = firstSort?.column === column.name;
                return (
                  <TableHead
                    key={column.name}
                    scope="col"
                    aria-sort={
                      sorted
                        ? firstSort.descending
                          ? "descending"
                          : "ascending"
                        : undefined
                    }
                    className={cn("max-w-64", numeric && "text-right")}
                  >
                    <span className="block truncate">
                      <span className="font-mono text-ink">{column.name}</span>{" "}
                      <span className="font-normal">{typeLabel(column)}</span>
                    </span>
                  </TableHead>
                );
              })}
            </TableRow>
          </TableHeader>
          <TableBody>
            {list.isPending
              ? [0, 1, 2, 3, 4].map((i) => (
                  <TableRow key={i} aria-hidden="true">
                    <TableCell colSpan={columns.length + (canChange ? 1 : 0)}>
                      <div className="h-4 w-full animate-pulse rounded-sm bg-surface-subtle" />
                    </TableCell>
                  </TableRow>
                ))
              : rows.map((row) => {
                  const id = rowId(row);
                  return (
                    <TableRow
                      key={id}
                      data-state={openId === id ? "selected" : undefined}
                      onClick={() => onOpen(id)}
                      className="cursor-pointer data-[state=selected]:bg-brand-subtle [&>td]:py-0"
                    >
                      {canChange && (
                        <TableCell
                          className="w-10"
                          onClick={(e) => e.stopPropagation()}
                        >
                          <Checkbox
                            aria-label={`Select row ${id}`}
                            checked={selected.has(id)}
                            onCheckedChange={(checked) =>
                              setSelected((s) => {
                                const next = new Set(s);
                                if (checked === true) {
                                  next.add(id);
                                } else {
                                  next.delete(id);
                                }
                                return next;
                              })
                            }
                          />
                        </TableCell>
                      )}
                      {columns.map((column) => {
                        const kind = kindOf(column);
                        if (kind === "id") {
                          return (
                            <TableCell key={column.name} className="max-w-40">
                              <button
                                type="button"
                                ref={(el) => {
                                  if (el) {
                                    openers.current.set(id, el);
                                  } else {
                                    openers.current.delete(id);
                                  }
                                }}
                                aria-label={`Open row ${id}`}
                                className="block max-w-full truncate rounded-sm font-mono text-mono-small text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
                                onClick={(e) => {
                                  e.stopPropagation();
                                  onOpen(id);
                                }}
                              >
                                {id}
                              </button>
                            </TableCell>
                          );
                        }
                        return (
                          <TableCell
                            key={column.name}
                            className={cn(
                              "max-w-72",
                              (kind === "integer" || kind === "decimal") &&
                                "text-right",
                            )}
                          >
                            <CellValue
                              column={column}
                              row={row}
                              expansion={grid.expansions.get(column.name)}
                            />
                          </TableCell>
                        );
                      })}
                    </TableRow>
                  );
                })}
          </TableBody>
        </Table>
      </TableScroll>
      <div className="flex flex-wrap items-center gap-3">
        <div className="flex items-center gap-2">
          <label htmlFor="rows-per-page" className="text-small text-ink-muted">
            Rows per page
          </label>
          <Select value={String(size)} onValueChange={(v) => onSize(Number(v))}>
            <SelectTrigger id="rows-per-page" size="sm" className="w-20">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              {pageSizes.map((n) => (
                <SelectItem key={n} value={String(n)}>
                  {n}
                </SelectItem>
              ))}
            </SelectContent>
          </Select>
        </div>
        <div className="ml-auto flex items-center gap-2">
          <Button
            variant="secondary"
            size="sm"
            aria-disabled={previousOff}
            className="aria-disabled:cursor-not-allowed aria-disabled:opacity-50"
            onClick={() => !previousOff && go(stack.slice(0, -1))}
          >
            Previous
          </Button>
          <Button
            variant="secondary"
            size="sm"
            aria-disabled={nextOff}
            className="aria-disabled:cursor-not-allowed aria-disabled:opacity-50"
            onClick={() => !nextOff && nextCursor && go([...stack, nextCursor])}
          >
            Next
          </Button>
        </div>
      </div>
      <p role="status" aria-live="polite" className="sr-only">
        {announce}
      </p>
      {canChange && (
        <ConfirmDialog
          open={confirming}
          onOpenChange={(open) => {
            setConfirming(open);
            if (!open) {
              setProgress(null);
            }
          }}
          title={`Delete ${plural(chosen.length, "row")}?`}
          description={
            progress === null ? (
              [fileDeleteNote(table), "This cannot be undone."]
                .filter(Boolean)
                .join(" ")
            ) : (
              <span role="status">
                Deleting {formatCount(progress)} of {formatCount(chosen.length)}
                …
              </span>
            )
          }
          action="Delete"
          destructive
          onConfirm={async () => {
            const total = chosen.length;
            const report = await deleteRows(
              project,
              database,
              table.name,
              chosen,
              setProgress,
            );
            onDeleted(report, total);
          }}
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            focusHeading();
          }}
        />
      )}
    </div>
  );
}

/** A failed list (AC-17): a bad filter or sort, a timeout, or any other problem with "Try again". */
function GridError({
  error,
  retry,
  onClearAll,
}: {
  error: unknown;
  retry: () => void;
  onClearAll: () => void;
}) {
  const api = error instanceof OrvanoApiError ? error : null;
  const badQuery =
    api !== null &&
    (api.code === "db.column_not_found" ||
      (api.code === "request.validation_failed" &&
        api.errors.some((e) => /^(filter|sort)/.test(e.field))));
  if (badQuery) {
    return (
      <div
        role="alert"
        className="flex flex-col items-start gap-3 rounded-md border border-danger bg-danger-subtle p-4 text-body text-ink"
      >
        <div className="flex flex-col gap-1">
          <p className="font-semibold">The filter or sort could not be used</p>
          <p>{api.detail}</p>
          {api.hint && <p>{api.hint}</p>}
        </div>
        <Button variant="secondary" onClick={onClearAll}>
          Clear filters and sort
        </Button>
      </div>
    );
  }
  if (api?.code === "db.query_timeout") {
    const words = problemWords(api);
    return (
      <div
        role="alert"
        className="flex flex-col items-start gap-3 rounded-md border border-danger bg-danger-subtle p-4 text-body text-ink"
      >
        <div className="flex flex-col gap-1">
          <p className="font-semibold">{words.title}</p>
          <p>{words.body}</p>
        </div>
        <Button variant="secondary" onClick={retry}>
          Try again
        </Button>
      </div>
    );
  }
  return <LoadError error={error} retry={retry} />;
}
