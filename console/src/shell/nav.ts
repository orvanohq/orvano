import {
  ArrowLeft,
  Database,
  Folder,
  Globe,
  KeyRound,
  LayoutDashboard,
  LayoutGrid,
  List,
  Mail,
  Radio,
  ScrollText,
  Settings,
  Sparkles,
  SquareFunction,
  Users,
  Webhook,
  type LucideIcon,
} from "lucide-react";

import type { MemberRole } from "@/auth/roles";

/**
 * One rail destination. Rails, the drawer, stub pages and page titles all read this list (spec 0003, "Nav config").
 * A later feature that builds a page changes its own entry only.
 */
export type NavItem = {
  /** Short label in the rail tooltip and the drawer. */
  label: string;
  /** The page `<title>` and `h1`. */
  title: string;
  icon: LucideIcon;
  /** The route without the `/console` base path, with its trailing slash. */
  route: `/${string}`;
  /** The one line under the page title. */
  description: string;
  /** The milestone the real page arrives in, shown on the stub. */
  milestone: string;
  /** The lowest role that sees the item in the rail and the drawer (spec 0011). Everyone when absent. */
  minRole?: MemberRole;
};

export const projectsItem = {
  label: "Projects",
  title: "Projects",
  icon: LayoutGrid,
  route: "/",
  description:
    "The projects on this instance. Dev and production are separate projects.",
  milestone: "M1",
} as const satisfies NavItem;

export const membersItem = {
  label: "Members",
  title: "Members",
  icon: Users,
  route: "/members/",
  description: "People who can sign in to this instance, and their roles.",
  milestone: "M1",
} as const satisfies NavItem;

export const auditLogItem = {
  label: "Audit log",
  title: "Audit log",
  icon: List,
  route: "/audit-log/",
  description:
    "Every change made on this instance, by people, keys and agents.",
  milestone: "M1",
  minRole: "admin",
} as const satisfies NavItem;

export const instanceSettingsItem = {
  label: "Instance settings",
  title: "Instance settings",
  icon: Settings,
  route: "/settings/",
  description:
    "Email and GitHub settings for this instance. Domains, backups and updates come later.",
  milestone: "M2",
  minRole: "admin",
} as const satisfies NavItem;

/** The instance rail, in order. */
export const instanceNav: readonly NavItem[] = [
  projectsItem,
  membersItem,
  auditLogItem,
  instanceSettingsItem,
];

/** The service rail, in the design system README order. Every link carries `?project=`. */
export const serviceNav = {
  overview: {
    label: "Overview",
    title: "Overview",
    icon: LayoutDashboard,
    route: "/project/overview/",
    description: "How this project is doing, and how to connect to it.",
    milestone: "M9",
  },
  auth: {
    label: "Auth",
    title: "Auth",
    icon: KeyRound,
    route: "/project/auth/",
    description: "Users, sign in methods and security settings.",
    milestone: "M2",
  },
  database: {
    label: "Database",
    title: "Database",
    icon: Database,
    route: "/project/database/",
    description: "Tables, schema, migrations and permissions.",
    milestone: "M3",
  },
  storage: {
    label: "Storage",
    title: "Storage",
    icon: Folder,
    route: "/project/storage/",
    description: "Buckets and files.",
    milestone: "M4",
  },
  realtime: {
    label: "Realtime",
    title: "Realtime",
    icon: Radio,
    route: "/project/realtime/",
    description: "Live events and connections.",
    milestone: "M4",
  },
  functions: {
    label: "Functions",
    title: "Functions",
    icon: SquareFunction,
    route: "/project/functions/",
    description:
      "Deploy, run, watch and call your functions, with their triggers, GitHub link and secrets.",
    milestone: "M5",
  },
  sites: {
    label: "Sites",
    title: "Sites",
    icon: Globe,
    route: "/project/sites/",
    description: "Deployments, previews and domains.",
    milestone: "M8",
  },
  webhooks: {
    label: "Webhooks",
    title: "Webhooks",
    icon: Webhook,
    route: "/project/webhooks/",
    description:
      "Send this project's events to your own HTTPS endpoints, signed with a secret.",
    milestone: "M5",
  },
  email: {
    label: "Email",
    title: "Email",
    icon: Mail,
    route: "/project/email/",
    description:
      "Send email to your users and topics now or later, keep templates and topics, read the log and set the project's own SMTP server.",
    milestone: "M5",
  },
  // Spec 0061: the AI rail item opens the Approvals page, its first real page ("AI" is the page's eyebrow).
  ai: {
    label: "AI",
    title: "Approvals",
    icon: Sparkles,
    route: "/project/ai/approvals/",
    description:
      "Destructive changes requested by AI agents wait here until a person approves them.",
    milestone: "M7",
  },
  logs: {
    label: "Logs",
    title: "Logs",
    icon: ScrollText,
    route: "/project/logs/",
    description: "Search every log this project produces.",
    milestone: "M9",
  },
  settings: {
    label: "Settings",
    title: "Settings",
    icon: Settings,
    route: "/project/settings/",
    description: "The project's name, its platforms and who can reach it.",
    milestone: "M1",
  },
} as const satisfies Record<string, NavItem>;

export const serviceNavItems: readonly NavItem[] = Object.values(serviceNav);

/** One sub page of a service, a tab under its page header (spec 0026). */
export type SubNavItem = {
  /** The tab's text. */
  label: string;
  /** The page `<title>`. */
  title: string;
  /** The route without the `/console` base path, with its trailing slash. */
  route: `/${string}`;
};

/**
 * The Auth area's sub pages, in tab order (spec 0026, AC-17; spec 0027, AC-17): Users is the landing tab, then Sign in
 * methods, Emails and Security. The rail's Auth item stays current on each.
 */
export const authNav = {
  users: { label: "Users", title: "Auth users", route: "/project/auth/" },
  signInMethods: {
    label: "Sign in methods",
    title: "Sign in methods",
    route: "/project/auth/sign-in-methods/",
  },
  emails: {
    label: "Emails",
    title: "Auth emails",
    route: "/project/auth/emails/",
  },
  security: {
    label: "Security",
    title: "Auth security",
    route: "/project/auth/security/",
  },
} as const satisfies Record<string, SubNavItem>;

export const authNavItems: readonly SubNavItem[] = Object.values(authNav);

/** One user of the project (spec 0027, AC-18): under Auth, opened from the Users tab, not a tab itself. */
export const authUserPage = {
  label: "User",
  title: "Auth user",
  route: "/project/auth/user/",
} as const satisfies SubNavItem;

/**
 * The Database area's sub pages (spec 0034, AC-1): the table tabs, which take `?table=`, the Migrations page and the
 * SQL console (spec 0039, AC-20). The landing page is the rail item itself; with `?table=` the same route is the Rows
 * tab (spec 0037, AC-1), so `rows` shares the Database entry's route and title.
 */
export const databaseNav = {
  rows: {
    label: "Rows",
    title: serviceNav.database.title,
    route: serviceNav.database.route,
  },
  schema: {
    label: "Schema",
    title: "Table schema",
    route: "/project/database/schema/",
  },
  permissions: {
    label: "Permissions",
    title: "Table permissions",
    route: "/project/database/permissions/",
  },
  indexes: {
    label: "Indexes",
    title: "Table indexes",
    route: "/project/database/indexes/",
  },
  migrations: {
    label: "Migrations",
    title: "Migrations",
    route: "/project/database/migrations/",
  },
  sql: {
    label: "SQL console",
    title: "SQL console",
    route: "/project/database/sql/",
  },
} as const satisfies Record<string, SubNavItem>;

/** The tabs of one table, in order (spec 0034, AC-1; spec 0037 puts Rows first). */
export const databaseTabs: readonly SubNavItem[] = [
  databaseNav.rows,
  databaseNav.schema,
  databaseNav.permissions,
  databaseNav.indexes,
];

/**
 * The Storage area's bucket tabs (spec 0052, AC-9): Files on the landing route with `?bucket=`, then Rules and Settings,
 * which also take `?bucket=`. The landing is the rail item itself, so `files` shares the Storage entry's route.
 */
export const storageNav = {
  files: {
    label: "Files",
    title: serviceNav.storage.title,
    route: serviceNav.storage.route,
  },
  rules: {
    label: "Rules",
    title: "Bucket rules",
    route: "/project/storage/rules/",
  },
  settings: {
    label: "Settings",
    title: "Bucket settings",
    route: "/project/storage/settings/",
  },
} as const satisfies Record<string, SubNavItem>;

/** The tabs of one bucket, in order (spec 0052, AC-9). */
export const storageTabs: readonly SubNavItem[] = Object.values(storageNav);

/**
 * The Email area's tabs (spec 0054, AC-27): Send on the landing route, then Topics and SMTP. The rail's Email item
 * stays current on each.
 */
export const emailNav = {
  send: {
    label: "Send",
    title: serviceNav.email.title,
    route: serviceNav.email.route,
  },
  templates: {
    label: "Templates",
    title: "Email templates",
    route: "/project/email/templates/",
  },
  topics: {
    label: "Topics",
    title: "Email topics",
    route: "/project/email/topics/",
  },
  log: {
    label: "Log",
    title: "Email log",
    route: "/project/email/log/",
  },
  smtp: {
    label: "SMTP",
    title: "Project SMTP",
    route: "/project/email/smtp/",
  },
} as const satisfies Record<string, SubNavItem>;

/** The Email tabs, in order (spec 0054, AC-27; spec 0056, AC-20 adds Templates and Log). */
export const emailTabs: readonly SubNavItem[] = Object.values(emailNav);

/** One app email template (spec 0056, AC-20): under Email, opened from the Templates tab with `?key=`, not a tab itself. */
export const emailTemplatePage = {
  label: "Template",
  title: "Email template",
  route: "/project/email/template/",
} as const satisfies SubNavItem;

/**
 * The tabs of one function (spec 0068, AC-3): Deployments on the landing route with `?function=`, then Runs, Logs,
 * Triggers, Invoke, GitHub and Settings, which also take `?function=`. The landing is the rail item itself.
 */
export const functionsNav = {
  deployments: {
    label: "Deployments",
    title: serviceNav.functions.title,
    route: serviceNav.functions.route,
  },
  runs: {
    label: "Runs",
    title: "Function runs",
    route: "/project/functions/runs/",
  },
  logs: {
    label: "Logs",
    title: "Function logs",
    route: "/project/functions/logs/",
  },
  triggers: {
    label: "Triggers",
    title: "Function triggers",
    route: "/project/functions/triggers/",
  },
  invoke: {
    label: "Invoke",
    title: "Invoke a function",
    route: "/project/functions/invoke/",
  },
  github: {
    label: "GitHub",
    title: "Function GitHub link",
    route: "/project/functions/github/",
  },
  settings: {
    label: "Settings",
    title: "Function settings",
    route: "/project/functions/settings/",
  },
} as const satisfies Record<string, SubNavItem>;

/** The tabs of one function, in order (spec 0068, AC-3). */
export const functionTabs: readonly SubNavItem[] = Object.values(functionsNav);

/** The project's function secrets (spec 0068, AC-15): under Functions, linked from the Functions panel, not a tab. */
export const functionSecretsPage = {
  label: "Secrets",
  title: "Function secrets",
  route: "/project/functions/secrets/",
} as const satisfies SubNavItem;

/** The sub pages of each rail item that has them, by the item's route: its tabs, then pages opened from them. */
const subNav: Record<string, readonly SubNavItem[]> = {
  [serviceNav.auth.route]: [...authNavItems, authUserPage],
  [serviceNav.database.route]: Object.values(databaseNav),
  [serviceNav.storage.route]: storageTabs,
  [serviceNav.functions.route]: [...functionTabs, functionSecretsPage],
  [serviceNav.email.route]: [...emailTabs, emailTemplatePage],
};

/** The service rail's link back to Projects. It is never the current item. */
export const backToProjects = {
  label: "Projects",
  icon: ArrowLeft,
  route: "/",
} as const;

export const kitTitle = "Base components";
export const notFoundTitle = "Page not found";

/** Which rail a page shows: decided from the path alone, so the first paint already has it. */
export type RailKind = "instance" | "service" | "none";

/** Adds the trailing slash `usePathname()` may leave off, so routes compare exactly. */
export function normalisePath(pathname: string): string {
  return pathname.endsWith("/") ? pathname : `${pathname}/`;
}

export function railFor(pathname: string): RailKind {
  const path = normalisePath(pathname);
  if (instanceNav.some((item) => item.route === path)) {
    return "instance";
  }
  // Only known service routes: an unknown /project/… path is a not found page, which has no rail.
  if (
    serviceNavItems.some((item) => item.route === path) ||
    Object.values(subNav).some((items) => items.some((i) => i.route === path))
  ) {
    return "service";
  }
  return "none";
}

/** Whether `item` is the current page, or one of its sub pages is. */
export function isCurrent(
  item: Pick<NavItem, "route">,
  pathname: string,
): boolean {
  const path = normalisePath(pathname);
  return (
    item.route === path ||
    (subNav[item.route]?.some((sub) => sub.route === path) ?? false)
  );
}
