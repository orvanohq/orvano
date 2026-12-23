import {
  Archive,
  ArrowRight,
  Bot,
  CircleArrowUp,
  Columns3,
  Database,
  DatabaseBackup,
  DatabaseZap,
  Download,
  Copy,
  FolderOpen,
  FolderPlus,
  Globe,
  KeyRound,
  ListPlus,
  LogOut,
  Mail,
  MessageSquareWarning,
  Monitor,
  MonitorSmartphone,
  Moon,
  PanelLeft,
  Pencil,
  Plus,
  Radio,
  RefreshCw,
  Rocket,
  Rows3,
  Send,
  Smartphone,
  Sun,
  Trash2,
  Upload,
  UserPlus,
  Zap,
  type LucideIcon,
} from "lucide-react";
import { defaultFilter } from "cmdk";
import {
  useEffect,
  useMemo,
  useRef,
  useState,
  type KeyboardEvent as ReactKeyboardEvent,
  type PointerEvent as ReactPointerEvent,
} from "react";

import { hasRole, useRole } from "@/auth/roles";
import { useSession } from "@/auth/session";
import {
  Command,
  CommandGroup,
  CommandInput,
  CommandItem,
  CommandList,
  CommandShortcut,
} from "@/components/ui/command";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogTitle,
} from "@/components/ui/dialog";
import { feedbackUrl } from "@/feedback/feedback";
import { inDialog, isModKey, shortcutLabel } from "@/lib/keys";
import { databaseOf, withDatabase } from "@/database/database-name";
import { cn } from "@/lib/utils";
import { useAllProjects } from "@/projects/projects";
import { NewProjectDialog } from "@/projects/new-project-dialog";
import { focusHeading } from "@/router/page-effects";
import {
  basePath,
  onAddressChange,
  pageKey,
  usePage,
  usePathname,
  useRouter,
  useSearch,
} from "@/router/navigation";
import { pages, type PageArea, type PageEntry } from "@/router/pages";
import {
  databaseTabs,
  functionTabs,
  serviceNav,
  siteTabs,
  storageTabs,
  type SubNavItem,
} from "@/shell/nav";
import { projectHref, switchHref, useProjectId } from "@/shell/project-id";
import { useTheme } from "@/shell/theme";

import {
  paletteActionIds,
  paletteActions,
  type PaletteActionId,
  type ResourceKind,
} from "./actions";
import {
  followIntent,
  requestIntent,
  sameAddress,
  setIntentExpiredHandler,
  setIntentRefusedHandler,
} from "./intent";
import { palettePages, type PalettePage } from "./pages";
import { recordRecent, useRecents, type RecentItem } from "./recents";
import {
  pageHref,
  resourceHref,
  resourceKinds,
  resourceLanding,
  useProjectResources,
  type Resource,
  type ResourceList,
} from "./resources";
import {
  announce,
  expectArrival,
  noteNewTab,
  paletteBack,
  paletteTrigger,
  restorePaletteFocus,
  setPaletteBack,
  takeArrival,
  takeNewTab,
  setPaletteOpen,
  togglePalette,
  useAnnouncement,
  usePaletteOpen,
} from "./store";

/** How long the results count waits for typing to stop (AC-10). */
const countDelay = 300;

/** At most this many recent items show (AC-15). */
const recentShown = 5;

/** Each action's icon (AC-8); destructive ones get the trash icon (AC-17). */
const actionIcons: Record<PaletteActionId, LucideIcon> = {
  "theme.system": Monitor,
  "theme.light": Sun,
  "theme.dark": Moon,
  "sidebar.toggle": PanelLeft,
  "account.change_password": KeyRound,
  "account.sign_out": LogOut,
  "account.sign_out_everywhere": MonitorSmartphone,
  "feedback.report": MessageSquareWarning,
  "project.copy_id": Copy,
  "project.new": FolderPlus,
  "members.invite": UserPlus,
  "backups.open": Archive,
  "updates.open": CircleArrowUp,
  "backups.back_up_now": DatabaseBackup,
  "database.create": DatabaseZap,
  "database.new_table": Plus,
  "database.add_column": Columns3,
  "database.add_index": ListPlus,
  "database.insert_row": Rows3,
  "database.rename_table": Pencil,
  "database.drop_table": Trash2,
  "database.backups": DatabaseBackup,
  "storage.new_bucket": Plus,
  "storage.upload": Upload,
  "storage.delete_bucket": Trash2,
  "functions.new": Plus,
  "functions.deploy": Rocket,
  "functions.add_trigger": Zap,
  "functions.add_secret": KeyRound,
  "functions.delete": Trash2,
  "sites.new": Plus,
  "sites.deploy": Rocket,
  "sites.add_domain": Globe,
  "email.new_template": Mail,
  "email.new_topic": Plus,
  "email.delete_template": Trash2,
  "webhooks.add": Plus,
  "webhooks.send_test": Send,
  "webhooks.rotate_secret": RefreshCw,
  "webhooks.delete": Trash2,
  "realtime.add_rule": Radio,
  "ai.issue_token": Bot,
  "settings.add_platform": Smartphone,
  "settings.create_api_key": KeyRound,
  "settings.rotate_signing_key": RefreshCw,
  "settings.rename_project": Pencil,
  "settings.export_config": Download,
  "settings.delete_project": Trash2,
};

/** The theme each theme action picks. */
const themeOf: Partial<Record<PaletteActionId, "system" | "light" | "dark">> = {
  "theme.system": "system",
  "theme.light": "light",
  "theme.dark": "dark",
};

/** The tabs a resource of a kind opens in (AC-5); the other kinds have one page each. */
const kindTabs: Partial<Record<ResourceKind, readonly SubNavItem[]>> = {
  table: databaseTabs,
  bucket: storageTabs,
  function: functionTabs,
  site: siteTabs,
};

/** Each resource kind's rail icon, for its items. */
const kindIcons: Record<ResourceKind, LucideIcon> = {
  database: Database,
  table: serviceNav.database.icon,
  bucket: serviceNav.storage.icon,
  function: serviceNav.functions.icon,
  site: serviceNav.sites.icon,
  email_template: serviceNav.email.icon,
  webhook: serviceNav.webhooks.icon,
};

/** An action's text without its "…", for a sentence ("Delete bucket"). */
const plainText = (id: PaletteActionId) =>
  paletteActions[id].text.replace(/…$/, "");

/** The address the console shows now, without `/console`, read when an action runs. */
function currentAddress(): string {
  const { pathname, search } = window.location;
  const path = pathname.startsWith(basePath)
    ? pathname.slice(basePath.length) || "/"
    : pathname;
  return path + search;
}

/** Focus somewhere sensible when the palette closed and nothing else took it (a refused or expired action). */
function focusPage() {
  if (
    document.activeElement === null ||
    document.activeElement === document.body
  ) {
    document.querySelector<HTMLElement>("main#main h1")?.focus();
  }
}

/** What runs once the palette has closed (AC-11): a move, an intent, or an in place action. */
type After = {
  run: () => void;
  /** Give focus back first (theme, sidebar, copy); otherwise the page or its dialog takes it. */
  restoreFocus: boolean;
};

/**
 * The command palette (spec 0088): the ⌘K or Ctrl+K handler, the dialog, the follower that tells a pending intent
 * where the address went, and the polite announcer the actions speak through after the dialog closed. Mounted once
 * in `ConsoleShell`; `toggleSidebar` is the shell's own toggle, or null on a page without a sidebar.
 */
export function CommandPalette({
  toggleSidebar,
}: {
  toggleSidebar: (() => void) | null;
}) {
  const open = usePaletteOpen();
  const after = useRef<After | null>(null);
  const [creating, setCreating] = useState(false);
  const opener = useRef<HTMLElement | null>(null);
  const pathname = usePathname();
  const search = useSearch();

  // ⌘K on macOS, Ctrl+K elsewhere, from anywhere on the page but inside another dialog (AC-1).
  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (!isModKey(event, "k", { platform: true }) || inDialog(event.target)) {
        return;
      }
      event.preventDefault();
      togglePalette();
    };
    window.addEventListener("keydown", onKeyDown, true);
    return () => window.removeEventListener("keydown", onKeyDown, true);
  }, []);

  // Every address moves a pending intent on (AC-13), as the router makes the move: a page that never rendered (a
  // project switch overtaken by Back) still drops it.
  useEffect(() => onAddressChange(followIntent), []);

  // A move announced by the palette is said once its page has rendered.
  useEffect(() => {
    const arrived = takeArrival(pathname + search, sameAddress);
    if (arrived) {
      focusHeading();
      announce(arrived);
    }
  }, [pathname, search]);

  useEffect(() => {
    setIntentExpiredHandler((intent) => {
      announce(
        `${plainText(intent.action)} could not open. Try again from the page.`,
      );
    });
    setIntentRefusedHandler((action) => {
      announce(`You cannot ${plainText(action).toLowerCase()} here.`);
      focusPage();
    });
    return () => {
      setIntentExpiredHandler(() => {});
      setIntentRefusedHandler(() => {});
    };
  }, []);

  // The palette closes on any move made elsewhere (Back, a link under the scrim cannot be clicked, but Back can).
  useEffect(() => {
    return () => setPaletteOpen(false);
  }, []);

  return (
    <>
      <Dialog open={open} onOpenChange={setPaletteOpen}>
        <DialogContent
          data-palette=""
          size="lg"
          showCloseButton={false}
          className="top-0 max-h-none w-full translate-y-0 gap-0 overflow-hidden rounded-t-none p-0 motion-reduce:animate-none sm:top-[15vh] sm:w-[calc(100%-2rem)] sm:rounded-lg"
          onEscapeKeyDown={(event) => {
            if (paletteBack()) {
              event.preventDefault();
            }
          }}
          onCloseAutoFocus={(event) => {
            // Opened from state, not a trigger: the palette gives focus back itself (WCAG 2.4.3).
            event.preventDefault();
            const next = after.current;
            after.current = null;
            if (!next) {
              restorePaletteFocus();
              return;
            }
            if (next.restoreFocus) {
              restorePaletteFocus();
            }
            next.run();
          }}
        >
          <DialogTitle className="sr-only">Command palette</DialogTitle>
          <DialogDescription className="sr-only">
            Search pages, resources and actions. Use the arrow keys to move,
            Enter to choose and Escape to close.
          </DialogDescription>
          <PaletteBody
            toggleSidebar={toggleSidebar}
            onChoose={(next) => {
              after.current = next;
              setPaletteOpen(false);
            }}
            onNewProject={() => {
              opener.current = paletteTrigger();
              setCreating(true);
            }}
          />
        </DialogContent>
      </Dialog>
      <NewProjectDialog
        open={creating}
        onOpenChange={setCreating}
        opener={opener}
      />
      <Announcer />
    </>
  );
}

/** The palette's polite region, outside the dialog so it is heard after the dialog closed (AC-11 to AC-13). */
function Announcer() {
  const { text, id } = useAnnouncement();
  const region = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!region.current || id === 0) {
      return;
    }
    // Clear, then write on the next frame, so the same words said twice are still read.
    region.current.textContent = "";
    const frame = requestAnimationFrame(() => {
      if (region.current) {
        region.current.textContent = text;
      }
    });
    return () => cancelAnimationFrame(frame);
  }, [text, id]);
  return (
    <div
      ref={region}
      id="palette-announcer"
      role="status"
      aria-live="polite"
      aria-atomic="true"
      className="sr-only"
    />
  );
}

/** One row of the list. */
type Row = {
  value: string;
  text: string;
  keywords: string[];
  /** Words only a screen reader hears after the visible ones (", current page"). */
  extra?: string;
  icon: LucideIcon;
  detail?: string;
  /** A template's key, shown in monospace. */
  mono?: string;
  shortcut?: string;
  destructive?: boolean;
  /** Not filtered by the query (a loading, failed or cut line). */
  always?: boolean;
  /** Opens a page or resource: ⌘ or Ctrl opens it in a new tab instead (AC-11). */
  href?: string;
  onSelect: () => void;
};

type Group = { heading: string; rows: Row[]; loading?: string };

type Step =
  | { kind: "root" }
  | { kind: "target"; action: PaletteActionId; query: string }
  | { kind: "open"; resource: Resource; query: string };

/** Scores a row against the query with cmdk's own matcher (AC-9); 0 hides it. */
function score(row: Row, query: string): number {
  return defaultFilter(row.text, query, row.keywords);
}

/** Keeps the rows that match, best first, in a stable order; with no query, every row. */
function matching(rows: Row[], query: string): Row[] {
  if (query === "") {
    return rows;
  }
  return rows
    .map((row, index) => ({
      row,
      index,
      score: row.always ? 0.0001 : score(row, query),
    }))
    .filter((entry) => entry.score > 0)
    .sort((a, b) => b.score - a.score || a.index - b.index)
    .map((entry) => entry.row);
}

/**
 * What the dialog holds while open. Mounted on each open, so every open starts at the first step with an empty query
 * (AC-3). `onChoose` closes the palette and hands it what to run after (AC-11).
 */
function PaletteBody({
  toggleSidebar,
  onChoose,
  onNewProject,
}: {
  toggleSidebar: (() => void) | null;
  onChoose: (next: After) => void;
  onNewProject: () => void;
}) {
  const router = useRouter();
  const role = useRole();
  const page = usePage();
  const session = useSession();
  const account = session?.account.id ?? null;
  const projectState = useProjectId();
  const project = projectState.status === "valid" ? projectState.id : null;
  const pathname = usePathname();
  const search = useSearch();
  const params = useMemo(() => new URLSearchParams(search), [search]);
  const { theme, setTheme } = useTheme();
  const [query, setQuery] = useState("");
  const [step, setStep] = useState<Step>({ kind: "root" });
  const [selected, setSelected] = useState("");

  // The open database (spec 0094, AC-26): its tables are the palette's, and its table actions act in it.
  const openDatabase = databaseOf(params.get("database"));
  const resources = useProjectResources(project ?? "", true, openDatabase);
  const projects = useAllProjects(true);
  const recents = useRecents(account);
  const listOf = (kind: ResourceKind) =>
    resources.find((list) => list.kind === kind) as ResourceList;

  const area: PageArea | "instance" = page.area ?? "instance";
  const typed = query.trim();

  // Escape in the second step goes back instead of closing (AC-14).
  useEffect(() => {
    setPaletteBack(() => {
      if (step.kind === "root") {
        return false;
      }
      setQuery(step.query);
      setStep({ kind: "root" });
      return true;
    });
    return () => setPaletteBack(null);
  }, [step]);

  const consumeNewTab = () => {
    return takeNewTab();
  };

  /** Opens `href`: a new tab with ⌘ or Ctrl, else closes and moves (AC-11). */
  const go = (href: string, recent: RecentItem | null) => {
    if (recent && account) {
      recordRecent(account, recent);
    }
    if (consumeNewTab()) {
      window.open(`${basePath}${href}`, "_blank", "noopener");
      return;
    }
    const here = pathname + search;
    if (sameAddress(here, href) && sameAddress(href, here)) {
      // The page you are on: only close, and focus returns as on any close.
      setPaletteOpen(false);
      return;
    }
    const samePage =
      pageKey(
        new URL(href, "http://console").pathname,
        new URL(href, "http://console").search,
      ) === pageKey(pathname, search);
    onChoose({
      restoreFocus: false,
      run: () => {
        if (samePage) {
          // The page effects only act on a new page key; the palette finishes this move itself, once the address
          // shows it (a leave guard may hold it, and Cancel never commits it).
          expectArrival(href, page.title);
        }
        router.push(href);
      },
    });
  };

  /** Runs a page action through an intent, or an in place one, after the palette closed (AC-12, AC-13). */
  const runAction = (id: PaletteActionId, target: string | null) => {
    consumeNewTab();
    const action = paletteActions[id];
    const theme = themeOf[id];
    if (theme) {
      onChoose({ restoreFocus: true, run: () => setTheme(theme) });
      return;
    }
    if (id === "sidebar.toggle") {
      onChoose({ restoreFocus: true, run: () => toggleSidebar?.() });
      return;
    }
    if (id === "feedback.report") {
      onChoose({
        restoreFocus: true,
        run: () => window.open(feedbackUrl, "_blank", "noopener,noreferrer"),
      });
      return;
    }
    if (id === "project.copy_id") {
      const copied = project;
      onChoose({
        restoreFocus: true,
        run: () => {
          if (!copied) {
            return;
          }
          navigator.clipboard.writeText(copied).then(
            () => announce("Project ID copied"),
            () => announce(`Could not copy. The project ID is ${copied}.`),
          );
        },
      });
      return;
    }
    if (id === "project.new") {
      onChoose({ restoreFocus: false, run: onNewProject });
      return;
    }
    const here = pathname + search;
    let href = here;
    if (action.page !== "place") {
      const path = pages[action.page].path;
      href =
        action.scope === "project" && project
          ? projectHref(path, project)
          : path;
      const actionPage: PageEntry = pages[action.page];
      const inDatabase = actionPage.panel === "database";
      if (
        (action.target && target !== null && action.targetIn !== "intent") ||
        inDatabase
      ) {
        const at = new URL(href, "http://console");
        if (inDatabase) {
          withDatabase(at.searchParams, openDatabase);
        }
        if (action.target && target !== null && action.targetIn !== "intent") {
          at.searchParams.set(resourceKinds[action.target].param, target);
        }
        href = `${at.pathname}${at.search}`;
      }
    }
    // The project the consumer will read from its own address: none on an instance page (AC-13).
    const intentProject =
      action.page === "place"
        ? params.get("project")
        : pages[action.page].rail === "service"
          ? project
          : null;
    onChoose({
      restoreFocus: false,
      run: () => {
        const now = currentAddress();
        requestIntent(
          { action: id, project: intentProject, target, href },
          now,
        );
        followIntent(now);
        if (!sameAddress(now, href)) {
          router.push(href);
        }
      },
    });
  };

  // What the caller may see (AC-4, AC-8, AC-16).
  const visiblePages = useMemo(
    () =>
      palettePages().filter(
        (p) =>
          hasRole(role, p.minRole) && (p.area === null || project !== null),
      ),
    [role, project],
  );
  const repeated = useMemo(() => {
    const seen = new Map<string, number>();
    visiblePages.forEach((p) =>
      seen.set(p.title, (seen.get(p.title) ?? 0) + 1),
    );
    return seen;
  }, [visiblePages]);

  const pageRow = (p: PalettePage, value: string = p.key): Row => {
    const current = p.path === page.path;
    // A title two pages share says where it is; the area label already shows for project pages.
    const where =
      p.detail === null && (repeated.get(p.title) ?? 0) > 1 ? "Instance" : null;
    const extra = [where, current ? "current page" : null]
      .filter(Boolean)
      .map((words) => `, ${words}`)
      .join("");
    const href = pageHref(p.path, p.area ? project : null);
    return {
      value,
      text: p.title,
      keywords: p.keywords,
      extra,
      icon: p.icon,
      detail: p.detail ?? undefined,
      href,
      onSelect: () =>
        go(href, {
          kind: "page",
          key: p.key,
          project: p.area ? project : null,
          label: p.title,
        }),
    };
  };

  const openParam = (kind: ResourceKind) =>
    params.get(resourceKinds[kind].param);

  const resourceRow = (
    resource: Resource,
    value: string,
    openNow = false,
  ): Row => {
    const href = project ? resourceLanding(project, resource) : "/";
    const noun = resourceKinds[resource.kind].noun;
    return {
      value,
      // A database reads as what choosing it does (spec 0094, AC-26).
      text:
        resource.kind === "database"
          ? `Open database ${resource.label}`
          : resource.label,
      keywords: [resource.key, noun],
      extra: `, ${noun}${openNow ? ", open now" : ""}`,
      icon: kindIcons[resource.kind],
      mono: resource.detail,
      href,
      onSelect: () =>
        go(href, {
          kind: resource.kind,
          key: resource.key,
          project,
          label: resource.label,
          ...(resource.database === undefined
            ? {}
            : { database: resource.database }),
        }),
    };
  };

  /** A kind's loading, failed and cut lines (AC-6). */
  const stateRows = (list: ResourceList): { rows: Row[]; loading?: string } => {
    const { plural } = resourceKinds[list.kind];
    if (list.status === "pending") {
      return { rows: [], loading: `Loading ${plural}…` };
    }
    if (list.status === "error") {
      return {
        rows: [
          {
            value: `retry:${list.kind}`,
            text: `Could not load ${plural}. Try again`,
            keywords: [],
            icon: RefreshCw,
            always: true,
            onSelect: list.retry,
          },
        ],
      };
    }
    if (list.capped && project) {
      const landing = pages[landingPageOf(list.kind)];
      const href = projectHref(landing.path, project);
      return {
        rows: [
          {
            value: `capped:${list.kind}`,
            text: `Showing the first ${list.items.length} ${plural}. Open ${landing.title} for all.`,
            keywords: [],
            icon: ArrowRight,
            always: true,
            href,
            onSelect: () => go(href, null),
          },
        ],
      };
    }
    return { rows: [] };
  };

  // The first step's groups (AC-9).
  const rootGroups = (): Group[] => {
    const groups: Group[] = [];

    // Recent: the first 5 that fit the address and still exist (AC-15).
    const recentRows: Row[] = [];
    for (const item of recents) {
      if (recentRows.length === recentShown) {
        break;
      }
      if (item.project !== null && item.project !== project) {
        continue;
      }
      if (item.kind === "page") {
        const p = visiblePages.find((v) => v.key === item.key);
        if (p && (p.area === null) === (item.project === null)) {
          recentRows.push(pageRow(p, `recent:page:${item.key}`));
        }
        continue;
      }
      // A table chosen in another database is not in this one's list: it keeps its own database (spec 0094, AC-26).
      const elsewhere =
        item.kind === "table" &&
        databaseOf(item.database ?? null) !== openDatabase;
      const list = listOf(item.kind);
      const found = elsewhere
        ? undefined
        : list.items.find((r) => r.key === item.key);
      if (!elsewhere && list.status === "success" && !list.capped && !found) {
        continue;
      }
      recentRows.push(
        resourceRow(
          found ?? {
            kind: item.kind,
            key: item.key,
            label: item.label,
            ...(item.database === undefined ? {} : { database: item.database }),
          },
          `recent:${item.kind}:${item.database ?? ""}:${item.key}`,
        ),
      );
    }
    groups.push({ heading: "Recent", rows: recentRows });

    // Go to: the current area's pages first on an empty query.
    const ordered =
      typed === ""
        ? [
            ...visiblePages.filter((p) => (p.area ?? "instance") === area),
            ...visiblePages.filter((p) => (p.area ?? "instance") !== area),
          ]
        : visiblePages;
    groups.push({ heading: "Go to", rows: ordered.map((p) => pageRow(p)) });

    // Resources and projects only once there is text (AC-6, AC-7).
    if (typed !== "" && project) {
      for (const list of resources) {
        const state = stateRows(list);
        const rows: Row[] = [];
        for (const resource of list.items) {
          rows.push(resourceRow(resource, `${list.kind}:${resource.key}`));
          if (kindTabs[resource.kind]) {
            rows.push({
              value: `open:${resource.kind}:${resource.key}`,
              text: `Open ${resource.label} in…`,
              keywords: [
                resource.key,
                resourceKinds[resource.kind].noun,
                "tab",
              ],
              icon: ArrowRight,
              onSelect: () => {
                consumeNewTab();
                setStep({ kind: "open", resource, query });
                setQuery("");
              },
            });
          }
        }
        groups.push({
          heading: resourceKinds[list.kind].heading,
          rows: [...rows, ...state.rows],
          loading: state.loading,
        });
      }
    }
    if (typed !== "") {
      groups.push({
        heading: "Projects",
        rows: (projects.data ?? []).map((p) => ({
          value: `project:${p.id}`,
          text: p.name,
          keywords: [p.id, "project", "switch"],
          extra: p.id === project ? ", current project" : undefined,
          icon: FolderOpen,
          onSelect: () => {
            consumeNewTab();
            const href = switchHref(page.area, p.id);
            onChoose({ restoreFocus: false, run: () => router.push(href) });
          },
        })),
        loading:
          projects.status === "pending"
            ? "Loading projects…"
            : projects.status === "error"
              ? "The projects did not load. Open Projects to try again."
              : undefined,
      });
    }

    // Actions: what the role, the scope and the lists allow (AC-8), the current area's first.
    const allowed = paletteActionIds.filter((id) => {
      const action = paletteActions[id];
      if (!hasRole(role, action.minRole)) {
        return false;
      }
      if (action.scope === "project" && project === null) {
        return false;
      }
      if (id === "sidebar.toggle" && toggleSidebar === null) {
        return false;
      }
      if (action.target) {
        const list = listOf(action.target);
        return list.status === "pending" || list.items.length > 0;
      }
      return true;
    });
    const actionOrder =
      typed === ""
        ? [
            ...allowed.filter((id) => paletteActions[id].area === area),
            ...allowed.filter((id) => paletteActions[id].area !== area),
          ]
        : allowed;
    groups.push({
      heading: "Actions",
      rows: actionOrder.map((id) => {
        const action = paletteActions[id];
        const current = themeOf[id] !== undefined && themeOf[id] === theme;
        return {
          value: id,
          text: action.text,
          keywords: [...action.keywords],
          extra: current ? ", current" : undefined,
          icon: action.destructive ? Trash2 : actionIcons[id],
          destructive: action.destructive === true,
          shortcut: action.shortcut
            ? shortcutLabel(action.shortcut)
            : undefined,
          onSelect: () => {
            if (action.target) {
              setStep({ kind: "target", action: id, query });
              setQuery("");
              return;
            }
            runAction(id, null);
          },
        };
      }),
    });
    return groups;
  };

  // The second step of a target action: the kind's resources, the one open now first (AC-14).
  const targetGroups = (id: PaletteActionId, kind: ResourceKind): Group[] => {
    const list = listOf(kind);
    const open = openParam(kind);
    const items = [
      ...list.items.filter((r) => r.key === open),
      ...list.items.filter((r) => r.key !== open),
    ];
    const state = stateRows({ ...list, capped: false });
    return [
      {
        heading: resourceKinds[kind].heading,
        rows: [
          ...items.map((resource) => ({
            ...resourceRow(
              resource,
              `${kind}:${resource.key}`,
              resource.key === open,
            ),
            href: undefined,
            onSelect: () => runAction(id, resource.key),
          })),
          ...state.rows,
        ],
        loading: state.loading,
      },
    ];
  };

  // The second step of "Open … in…": the kind's tabs (AC-5).
  const openGroups = (resource: Resource): Group[] => {
    const tabs = kindTabs[resource.kind] ?? [];
    return [
      {
        heading: `Open ${resource.label} in`,
        rows: tabs.map((tab) => {
          const href = project
            ? resourceHref(tab.route, project, resource)
            : "/";
          return {
            value: `tab:${tab.route}`,
            text: `${resource.label} › ${tab.label}`,
            keywords: [tab.label],
            icon: kindIcons[resource.kind],
            href,
            onSelect: () =>
              go(href, {
                kind: resource.kind,
                key: resource.key,
                project,
                label: resource.label,
                ...(resource.database === undefined
                  ? {}
                  : { database: resource.database }),
              }),
          };
        }),
      },
    ];
  };

  const groups =
    step.kind === "root"
      ? rootGroups()
      : step.kind === "target"
        ? targetGroups(
            step.action,
            paletteActions[step.action].target as ResourceKind,
          )
        : openGroups(step.resource);

  const shown = groups.map((group) => ({
    ...group,
    rows: matching(group.rows, typed),
  }));
  const count = shown.reduce(
    (total, group) => total + group.rows.filter((row) => !row.always).length,
    0,
  );
  const loading = shown.some((group) => group.loading);
  const values = shown.flatMap((group) => group.rows.map((row) => row.value));

  // The highlight follows the list: a new query highlights the first match (as the project switcher does).
  const [seenQuery, setSeenQuery] = useState(typed);
  if (seenQuery !== typed) {
    setSeenQuery(typed);
    setSelected("");
  }
  const active = values.includes(selected) ? selected : (values[0] ?? "");

  const chip =
    step.kind === "target"
      ? paletteActions[step.action].text
      : step.kind === "open"
        ? `Open ${step.resource.label} in…`
        : null;
  const noun =
    step.kind === "target"
      ? resourceKinds[paletteActions[step.action].target as ResourceKind].noun
      : null;
  const placeholder =
    step.kind === "target"
      ? `Choose a ${noun}`
      : step.kind === "open"
        ? "Choose a tab"
        : "Search or run…";
  const inputName = chip
    ? `${chip.replace(/…$/, "")}. ${placeholder}`
    : "Search or run a command";

  const onKeyDownCapture = (event: ReactKeyboardEvent) => {
    if (event.key === "Enter") {
      noteNewTab(event.metaKey || event.ctrlKey);
    }
  };
  const onPointerDown = (event: ReactPointerEvent) => {
    noteNewTab(event.metaKey || event.ctrlKey);
  };

  return (
    <Command
      shouldFilter={false}
      vimBindings={false}
      loop={false}
      value={active}
      onValueChange={setSelected}
      label="Command palette"
      onKeyDownCapture={onKeyDownCapture}
      className="rounded-none bg-transparent"
    >
      <div className="flex items-center border-b border-border">
        {chip && (
          <span className="ml-3 flex shrink-0 items-center rounded-sm bg-surface-subtle px-2 py-0.5 text-small text-ink">
            <span className="sr-only">Step: </span>
            {chip}
          </span>
        )}
        <div className="min-w-0 flex-1">
          <CommandInput
            value={query}
            onValueChange={setQuery}
            placeholder={placeholder}
            aria-label={inputName}
            className="h-12 text-body"
            onKeyDown={(event) => {
              if (
                event.key === "Backspace" &&
                query === "" &&
                step.kind !== "root"
              ) {
                event.preventDefault();
                setQuery(step.query);
                setStep({ kind: "root" });
              }
            }}
          />
        </div>
      </div>
      <CommandList label="Results" className="max-h-[60vh] p-1">
        {shown.map((group) =>
          group.rows.length === 0 && !group.loading ? null : (
            <CommandGroup key={group.heading} heading={group.heading}>
              {group.rows.map((row) => (
                <PaletteRow
                  key={row.value}
                  row={row}
                  onPointerDown={onPointerDown}
                />
              ))}
              {group.loading && (
                // A disabled option, so the listbox holds only options; the keys skip it.
                <CommandItem
                  value={`loading:${group.heading}`}
                  disabled
                  className="text-small text-ink-muted data-[disabled=true]:opacity-100"
                >
                  {group.loading}
                </CommandItem>
              )}
            </CommandGroup>
          ),
        )}
      </CommandList>
      {typed !== "" && count === 0 && !loading && (
        // Outside the listbox, which may hold only options (AC-10, AC-18).
        <div className="px-3 pb-6 pt-5 text-center">
          <p className="text-body text-ink">No results for “{typed}”.</p>
          <p className="mt-1 text-small text-ink-muted">
            Try a page, a table name or an action such as New table.
          </p>
        </div>
      )}
      <ResultCount count={count} query={typed} />
    </Command>
  );
}

/** The landing page of a kind's area, for the cut line. */
function landingPageOf(kind: ResourceKind) {
  return kind === "database"
    ? "databases"
    : kind === "table"
      ? "database"
      : kind === "bucket"
        ? "storage"
        : kind === "function"
          ? "functions"
          : kind === "site"
            ? "sites"
            : kind === "email_template"
              ? "emailTemplates"
              : "webhooks";
}

function PaletteRow({
  row,
  onPointerDown,
}: {
  row: Row;
  onPointerDown: (event: ReactPointerEvent) => void;
}) {
  const Icon = row.icon;
  const described = row.destructive ? `${row.value}-destructive` : undefined;
  return (
    <CommandItem
      value={row.value}
      onSelect={row.onSelect}
      onPointerDown={onPointerDown}
      aria-describedby={described}
      className="min-h-9 data-[selected=true]:ring-2 data-[selected=true]:ring-ring data-[selected=true]:ring-inset pointer-coarse:min-h-11"
    >
      <Icon
        aria-hidden="true"
        className={cn("text-ink-muted", row.destructive && "text-destructive")}
      />
      <span className="min-w-0 truncate">{row.text}</span>
      {row.mono && (
        <span className="min-w-0 truncate font-mono text-mono-small text-ink-muted">
          {row.mono}
        </span>
      )}
      {row.detail && (
        <span className="ml-auto shrink-0 text-small text-ink-muted">
          {row.detail}
        </span>
      )}
      {row.shortcut && <CommandShortcut>{row.shortcut}</CommandShortcut>}
      {row.extra && <span className="sr-only">{row.extra}</span>}
      {described && (
        // Hidden, so it is only the item's description, never part of its name (AC-17).
        <span id={described} hidden>
          Destructive.
        </span>
      )}
    </CommandItem>
  );
}

/** Says how many items match, 300ms after the query stops changing, never on an empty query (AC-10). */
function ResultCount({ count, query }: { count: number; query: string }) {
  const [said, setSaid] = useState({ query: "", text: "" });
  useEffect(() => {
    if (query === "") {
      return;
    }
    const timer = window.setTimeout(() => {
      setSaid({
        query,
        text:
          count === 0
            ? "No results"
            : count === 1
              ? "1 result"
              : `${count} results`,
      });
    }, countDelay);
    return () => window.clearTimeout(timer);
  }, [count, query]);
  return (
    <div
      role="status"
      aria-live="polite"
      aria-atomic="true"
      className="sr-only"
    >
      {query !== "" && said.query === query ? said.text : ""}
    </div>
  );
}
