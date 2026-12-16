import { useQueryClient } from "@tanstack/react-query";
import { OrvanoApiError } from "orvano";
import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useState,
  type ReactNode,
} from "react";

import type {
  Migration,
  MigrationId,
  PlanMigrationRequest,
  ProjectId,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

import { problemWords, type AlertEntry } from "../field-errors";
import { databasesKey } from "../databases/databases";
import { databaseKey, migrationsKey } from "../schema";

import { MigrationReview } from "./migration-review";

/** The page heading every Database page renders, where focus lands when the control that opened a change is gone. */
export const headingId = "database-heading";

/** Where focus goes when the review closes: the opener (or the heading when it is gone), or the heading. */
export type FocusAfter = "origin" | "heading";

/** What a page asks for when it starts a change (spec 0034, *Flows*). */
export type ChangeOptions = {
  /** The control that opened the change; focus returns to it. */
  origin: HTMLElement | null;
  /** Runs after a successful apply (a rename moves the address); answers where focus goes. */
  onApplied?: (applied: Migration) => Promise<FocusAfter> | FocusAfter;
};

/** The plan in review: made here (`request` set, discarded on cancel) or opened from the history. */
type Review = {
  plan: Migration;
  request: PlanMigrationRequest | null;
  owned: boolean;
  options: ChangeOptions;
};

/** What the review dialog shows below the plan (AC-11, AC-12). */
export type ReviewOutcome =
  | { kind: "idle" }
  | { kind: "busy"; action: "apply" | "test" | "replan" }
  | { kind: "test_passed" }
  | {
      kind: "failed";
      statement: number | null;
      code: string;
      detail: string;
      test: boolean;
    }
  | { kind: "stale"; detail: string }
  | { kind: "wait"; seconds: number | null }
  | { kind: "problem"; title: string; body: string; entries: AlertEntry[] };

/** The page level alert of a change planned from a menu (AC-13). */
export type PageAlert = {
  title: string;
  body: string;
  entries: AlertEntry[];
  limitReached: boolean;
};

type Flow = {
  /** Plans a change from a dialog: `null` once the review opened, else the error for the dialog to show. */
  plan: (
    request: PlanMigrationRequest,
    options: ChangeOptions,
  ) => Promise<unknown>;
  /** Plans a change straight from a menu or button; errors land in the page alert. */
  planFromMenu: (request: PlanMigrationRequest, options: ChangeOptions) => void;
  /** Opens a planned migration from the history in the review dialog. */
  review: (migration: Migration, options: ChangeOptions) => void;
  /** Plans a stale or expired migration of the history again (AC-15); the old plan is kept. */
  planAgain: (migration: Migration, options: ChangeOptions) => Promise<void>;
  planning: boolean;
  notice: string | null;
  alert: PageAlert | null;
  dismissAlert: () => void;
};

const FlowContext = createContext<Flow | null>(null);

/** The Database area's change flow: every page's changes go through it (spec 0034, Decision). */
export function useMigrationFlow(): Flow {
  const flow = useContext(FlowContext);
  if (!flow) {
    throw new Error("useMigrationFlow is only for the Database area.");
  }
  return flow;
}

/** Focuses the page heading, waiting a few frames for a page that is still changing its address. */
export function focusHeading(tries = 20) {
  const heading = document.getElementById(headingId);
  if (heading) {
    heading.focus();
  } else if (tries > 0) {
    requestAnimationFrame(() => focusHeading(tries - 1));
  }
}

/** The plan's names where an error says which statement failed: `sql[3]` is 3. */
function failedStatement(error: OrvanoApiError): number | null {
  const match = /^sql\[(\d+)\]$/.exec(error.errors[0]?.field ?? "");
  return match ? Number(match[1]) : null;
}

/**
 * Holds the review dialog for the Database area (spec 0034, AC-9 to AC-13): plans, applies, test runs and discards,
 * keeps the page notice and the page alert, and discards a plan it made when the area unmounts with it still open.
 * Every call goes to the open database (spec 0094, AC-26), and an apply refreshes that database's reads only, plus
 * the database list's table counts.
 */
export function MigrationFlowProvider({
  project,
  database,
  children,
}: {
  project: string;
  database: string;
  children: ReactNode;
}) {
  const client = useQueryClient();
  const [review, setReview] = useState<Review | null>(null);
  const [open, setOpen] = useState(false);
  const [outcome, setOutcome] = useState<ReviewOutcome>({ kind: "idle" });
  const [typed, setTyped] = useState<string[]>([]);
  const [planning, setPlanning] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const [alert, setAlert] = useState<PageAlert | null>(null);
  const focusAfter = useRef<FocusAfter>("origin");
  const live = useRef<Review | null>(null);
  // A plan belongs to the database it was made in: when the database changes under an open review (history, an
  // edited address), the review closes here and the cleanup below discards the plan in its own database.
  const [reviewedIn, setReviewedIn] = useState(database);
  if (reviewedIn !== database) {
    setReviewedIn(database);
    setReview(null);
    setOpen(false);
    setOutcome({ kind: "idle" });
    setTyped([]);
  }
  // The database rides with the options, so a plan left open in one database is discarded in that same database.
  const options = useMemo(
    () => ({ project: project as ProjectId, database }),
    [project, database],
  );
  const call = useMemo(
    () => ({ project: options.project }) as const,
    [options],
  );

  const refreshMigrations = useCallback(
    () =>
      void client.invalidateQueries({
        queryKey: migrationsKey(options.project, options.database),
      }),
    [client, options],
  );

  const refreshDatabase = useCallback(
    () =>
      Promise.all([
        client.invalidateQueries({
          queryKey: databaseKey(options.project, options.database),
        }),
        client.invalidateQueries({ queryKey: databasesKey(options.project) }),
      ]),
    [client, options],
  );

  const discard = useCallback(
    (id: MigrationId) => {
      management.migration
        .discard(options.database, id, call)
        .catch(() => undefined)
        .finally(refreshMigrations);
    },
    [call, options, refreshMigrations],
  );

  // A plan this flow made and left open is discarded when the area goes away (spec 0034, AC-9).
  useEffect(
    () => () => {
      const left = live.current;
      live.current = null;
      if (left?.owned) {
        void management.migration
          .discard(options.database, left.plan.id, { project: options.project })
          .catch(() => undefined);
      }
    },
    [options],
  );

  const show = useCallback((next: Review) => {
    live.current = next;
    focusAfter.current = "origin";
    setReview(next);
    setTyped(next.plan.confirm.map(() => ""));
    setOutcome({ kind: "idle" });
    setOpen(true);
  }, []);

  const close = useCallback(
    (discardIt: boolean) => {
      const current = live.current;
      if (discardIt && current?.owned) {
        discard(current.plan.id);
      }
      live.current = null;
      setOpen(false);
    },
    [discard],
  );

  const plan = useCallback(
    async (request: PlanMigrationRequest, change: ChangeOptions) => {
      setNotice(null);
      try {
        const planned = await management.migration.plan(
          options.database,
          request,
          call,
        );
        refreshMigrations();
        show({ plan: planned, request, owned: true, options: change });
        return null;
      } catch (error) {
        return error;
      }
    },
    [call, options, refreshMigrations, show],
  );

  const planFromMenu = useCallback(
    (request: PlanMigrationRequest, change: ChangeOptions) => {
      setAlert(null);
      setPlanning(true);
      void plan(request, change).then((error) => {
        setPlanning(false);
        if (error === null) {
          return;
        }
        const words = problemWords(error);
        setAlert({
          ...words,
          entries:
            error instanceof OrvanoApiError
              ? error.errors.map((e) => ({ field: e.field, detail: e.detail }))
              : [],
          limitReached:
            error instanceof OrvanoApiError &&
            error.code === "db.limit_reached",
        });
      });
    },
    [plan],
  );

  const reviewExisting = useCallback(
    (migration: Migration, change: ChangeOptions) => {
      setNotice(null);
      show({ plan: migration, request: null, owned: false, options: change });
    },
    [show],
  );

  const planAgainFromHistory = useCallback(
    async (migration: Migration, change: ChangeOptions) => {
      const request: PlanMigrationRequest = {
        description: migration.description,
        operations: migration.operations,
      };
      const error = await plan(request, change);
      if (error !== null) {
        const words = problemWords(error);
        setAlert({
          ...words,
          entries:
            error instanceof OrvanoApiError
              ? error.errors.map((e) => ({ field: e.field, detail: e.detail }))
              : [],
          limitReached:
            error instanceof OrvanoApiError &&
            error.code === "db.limit_reached",
        });
      }
    },
    [plan],
  );

  const applied = useCallback(
    async (result: Migration, current: Review) => {
      live.current = null;
      await refreshDatabase();
      focusAfter.current = current.options.onApplied
        ? await current.options.onApplied(result)
        : "origin";
      setNotice(
        result.version === null
          ? "Applied."
          : `Applied. Schema version ${result.version}.`,
      );
      setOpen(false);
    },
    [refreshDatabase],
  );

  const handleFailure = useCallback(
    (error: unknown, test: boolean) => {
      if (error instanceof OrvanoApiError) {
        switch (error.code) {
          case "db.migration_failed":
            setOutcome({
              kind: "failed",
              statement: failedStatement(error),
              code: error.errors[0]?.code ?? "",
              detail: error.errors[0]?.detail ?? error.detail,
              test,
            });
            return;
          case "db.plan_stale":
          case "db.migration_expired":
            setOutcome({ kind: "stale", detail: error.detail });
            return;
          case "db.apply_in_progress":
            setOutcome({ kind: "wait", seconds: error.retryAfter });
            return;
          case "db.migration_not_planned":
          case "db.migration_not_found":
            live.current = null;
            setNotice(
              "That plan was applied or discarded elsewhere. The page shows the schema as it is now.",
            );
            void refreshDatabase();
            setOpen(false);
            return;
        }
      }
      const words = problemWords(error);
      setOutcome({
        kind: "problem",
        ...words,
        entries:
          error instanceof OrvanoApiError
            ? error.errors.map((e) => ({ field: e.field, detail: e.detail }))
            : [],
      });
    },
    [refreshDatabase],
  );

  const apply = useCallback(async () => {
    const current = live.current;
    if (!current) {
      return;
    }
    setOutcome({ kind: "busy", action: "apply" });
    try {
      const body = current.plan.confirm.length > 0 ? { confirm: typed } : {};
      const result = await management.migration.apply(
        options.database,
        current.plan.id,
        body,
        call,
      );
      await applied(result, current);
    } catch (error) {
      handleFailure(error, false);
    }
  }, [applied, call, handleFailure, options, typed]);

  const testRun = useCallback(async () => {
    const current = live.current;
    if (!current) {
      return;
    }
    setOutcome({ kind: "busy", action: "test" });
    try {
      // The answer looks applied, so it never goes into a cache (spec 0034, AC-11).
      await management.migration.dryRun.apply(
        options.database,
        current.plan.id,
        { confirm: current.plan.confirm },
        call,
      );
      setOutcome({ kind: "test_passed" });
    } catch (error) {
      handleFailure(error, true);
    }
  }, [call, handleFailure, options]);

  const replan = useCallback(async () => {
    const current = live.current;
    if (!current) {
      return;
    }
    setOutcome({ kind: "busy", action: "replan" });
    const request = current.request ?? {
      description: current.plan.description,
      operations: current.plan.operations,
    };
    try {
      const planned = await management.migration.plan(
        options.database,
        request,
        call,
      );
      if (current.owned) {
        discard(current.plan.id);
      } else {
        refreshMigrations();
      }
      const next: Review = {
        plan: planned,
        request,
        owned: true,
        options: current.options,
      };
      live.current = next;
      setReview(next);
      setTyped(planned.confirm.map(() => ""));
      setOutcome({ kind: "idle" });
    } catch (error) {
      const words = problemWords(error);
      setOutcome({
        kind: "problem",
        ...words,
        entries:
          error instanceof OrvanoApiError
            ? error.errors.map((e) => ({ field: e.field, detail: e.detail }))
            : [],
      });
    }
  }, [call, discard, options, refreshMigrations]);

  const restoreFocus = useCallback(
    (event: Event) => {
      event.preventDefault();
      const origin = review?.options.origin;
      if (focusAfter.current === "origin" && origin?.isConnected) {
        origin.focus();
      } else {
        focusHeading();
      }
    },
    [review],
  );

  const flow = useMemo<Flow>(
    () => ({
      plan,
      planFromMenu,
      review: reviewExisting,
      planAgain: planAgainFromHistory,
      planning,
      notice,
      alert,
      dismissAlert: () => setAlert(null),
    }),
    [
      alert,
      notice,
      plan,
      planAgainFromHistory,
      planFromMenu,
      planning,
      reviewExisting,
    ],
  );

  return (
    <FlowContext.Provider value={flow}>
      {children}
      {review && (
        <MigrationReview
          open={open}
          plan={review.plan}
          canPlanAgain={
            review.request !== null ||
            !review.plan.operations.some((op) => op.type === "set_rules")
          }
          outcome={outcome}
          typed={typed}
          onTypedChange={setTyped}
          onApply={() => void apply()}
          onTestRun={() => void testRun()}
          onPlanAgain={() => void replan()}
          onCancel={() => close(true)}
          onCloseAutoFocus={restoreFocus}
        />
      )}
    </FlowContext.Provider>
  );
}
