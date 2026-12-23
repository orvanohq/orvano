import {
  Database,
  Folder,
  Gauge,
  Globe,
  KeyRound,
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
import { notFoundPage, pages } from "@/router/pages";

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
  /** A placeholder page: listed by the dev server only (spec 0074, AC-19). */
  stub?: boolean;
};

export const projectsItem = {
  label: "Projects",
  title: pages.projects.title,
  icon: LayoutGrid,
  route: pages.projects.path,
  description:
    "The projects on this instance. Dev and production are separate projects.",
  milestone: "M1",
} as const satisfies NavItem;

export const membersItem = {
  label: "Members",
  title: pages.members.title,
  icon: Users,
  route: pages.members.path,
  description: "People who can sign in to this instance, and their roles.",
  milestone: "M1",
} as const satisfies NavItem;

export const auditLogItem = {
  label: "Audit log",
  title: pages.auditLog.title,
  icon: List,
  route: pages.auditLog.path,
  description:
    "Every change made on this instance, by people, keys and agents.",
  milestone: "M1",
  minRole: "admin",
} as const satisfies NavItem;

export const instanceSettingsItem = {
  label: "Instance settings",
  title: pages.instanceSettings.title,
  icon: Settings,
  route: pages.instanceSettings.path,
  description:
    "Email, GitHub and backups for this instance. Updates come later.",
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
    title: pages.overview.title,
    icon: Gauge,
    route: pages.overview.path,
    description: "How this project is doing, and how to connect to it.",
    milestone: "M9",
  },
  auth: {
    label: "Auth",
    title: "Auth",
    icon: KeyRound,
    route: pages.authUsers.path,
    description: "Users, sign in methods and security settings.",
    milestone: "M2",
  },
  // Spec 0094, AC-26: the Database item opens the Databases page and stays current on every database's pages.
  database: {
    label: "Database",
    title: pages.databases.title,
    icon: Database,
    route: pages.databases.path,
    description: "Databases, their tables, schema, migrations and permissions.",
    milestone: "M3",
  },
  storage: {
    label: "Storage",
    title: pages.storage.title,
    icon: Folder,
    route: pages.storage.path,
    description: "Buckets and files.",
    milestone: "M4",
  },
  realtime: {
    label: "Realtime",
    title: pages.realtime.title,
    icon: Radio,
    route: pages.realtime.path,
    description: "Live events and connections.",
    milestone: "M4",
  },
  functions: {
    label: "Functions",
    title: pages.functions.title,
    icon: SquareFunction,
    route: pages.functions.path,
    description:
      "Deploy, run, watch and call your functions, with their triggers, GitHub link and secrets.",
    milestone: "M5",
  },
  sites: {
    label: "Sites",
    title: pages.sites.title,
    icon: Globe,
    route: pages.sites.path,
    description:
      "Deploy static and Next.js sites, promote and roll back, read previews and set environment, GitHub links and custom domains.",
    milestone: "M8",
  },
  webhooks: {
    label: "Webhooks",
    title: pages.webhooks.title,
    icon: Webhook,
    route: pages.webhooks.path,
    description:
      "Send this project's events to your own HTTPS endpoints, signed with a secret.",
    milestone: "M5",
  },
  email: {
    label: "Email",
    title: pages.email.title,
    icon: Mail,
    route: pages.email.path,
    description:
      "Send email to your users and topics now or later, keep templates and topics, read the log and set the project's own SMTP server.",
    milestone: "M5",
  },
  // Spec 0080, AC-8: the AI item opens the AI area's Agents tab and stays current on its four tabs.
  ai: {
    label: "AI",
    title: pages.ai.title,
    icon: Sparkles,
    route: pages.ai.path,
    description:
      "Agents connected to this project, what they changed, their approvals and how to connect one.",
    milestone: "M7",
  },
  logs: {
    label: "Logs",
    title: pages.logs.title,
    icon: ScrollText,
    route: pages.logs.path,
    description: "Search every log this project produces.",
    milestone: "M9",
  },
  settings: {
    label: "Settings",
    title: pages.settings.title,
    icon: Settings,
    route: pages.settings.path,
    description: "The project's name, its platforms and who can reach it.",
    milestone: "M1",
  },
} as const satisfies Record<string, NavItem>;

export const serviceNavItems: readonly NavItem[] = Object.values(serviceNav);

/**
 * The project sidebar's groups, in order, with a separator between groups (spec 0074, AC-18: after Overview, Sites and
 * Email), and Settings alone at the bottom.
 */
export const serviceNavGroups: readonly (readonly NavItem[])[] = [
  [serviceNav.overview],
  [
    serviceNav.auth,
    serviceNav.database,
    serviceNav.storage,
    serviceNav.realtime,
    serviceNav.functions,
    serviceNav.sites,
  ],
  [serviceNav.webhooks, serviceNav.email],
  [serviceNav.ai, serviceNav.logs],
];
export const serviceNavFooter: NavItem = serviceNav.settings;

/** The instance sidebar: one group, with Instance settings at the bottom. */
export const instanceNavGroups: readonly (readonly NavItem[])[] = [
  [projectsItem, membersItem, auditLogItem],
];
export const instanceNavFooter: NavItem = instanceSettingsItem;

/** Placeholder pages show only on the dev server (spec 0074, AC-19). */
export function isListed(item: Pick<NavItem, "stub">): boolean {
  return !item.stub || import.meta.env?.DEV === true;
}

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
  users: {
    label: "Users",
    title: pages.authUsers.title,
    route: pages.authUsers.path,
  },
  signInMethods: {
    label: "Sign in methods",
    title: pages.authSignInMethods.title,
    route: pages.authSignInMethods.path,
  },
  emails: {
    label: "Emails",
    title: pages.authEmails.title,
    route: pages.authEmails.path,
  },
  security: {
    label: "Security",
    title: pages.authSecurity.title,
    route: pages.authSecurity.path,
  },
} as const satisfies Record<string, SubNavItem>;

export const authNavItems: readonly SubNavItem[] = Object.values(authNav);

/** One user of the project (spec 0027, AC-18): under Auth, opened from the Users tab, not a tab itself. */
export const authUserPage = {
  label: "User",
  title: pages.authUser.title,
  route: pages.authUser.path,
} as const satisfies SubNavItem;

/**
 * The Database area's sub pages (spec 0034, AC-1): one database's landing, its table tabs, which take `?table=`, its
 * Migrations page and SQL console (spec 0039, AC-20), all with `?database=` (spec 0094, AC-26), and the project's
 * Backups (spec 0092, AC-21), linked from the Databases page. With `?table=` the landing route is the Rows tab (spec
 * 0037, AC-1), so `rows` is the landing's entry.
 */
export const databaseNav = {
  rows: {
    label: "Rows",
    title: pages.database.title,
    route: pages.database.path,
  },
  schema: {
    label: "Schema",
    title: pages.databaseSchema.title,
    route: pages.databaseSchema.path,
  },
  permissions: {
    label: "Permissions",
    title: pages.databasePermissions.title,
    route: pages.databasePermissions.path,
  },
  indexes: {
    label: "Indexes",
    title: pages.databaseIndexes.title,
    route: pages.databaseIndexes.path,
  },
  migrations: {
    label: "Migrations",
    title: pages.databaseMigrations.title,
    route: pages.databaseMigrations.path,
  },
  sql: {
    label: "SQL console",
    title: pages.databaseSql.title,
    route: pages.databaseSql.path,
  },
  backups: {
    label: "Backups",
    title: pages.databaseBackups.title,
    route: pages.databaseBackups.path,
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
    title: pages.storageRules.title,
    route: pages.storageRules.path,
  },
  settings: {
    label: "Settings",
    title: pages.storageSettings.title,
    route: pages.storageSettings.path,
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
    title: pages.emailTemplates.title,
    route: pages.emailTemplates.path,
  },
  topics: {
    label: "Topics",
    title: pages.emailTopics.title,
    route: pages.emailTopics.path,
  },
  log: {
    label: "Log",
    title: pages.emailLog.title,
    route: pages.emailLog.path,
  },
  smtp: {
    label: "SMTP",
    title: pages.emailSmtp.title,
    route: pages.emailSmtp.path,
  },
} as const satisfies Record<string, SubNavItem>;

/** The Email tabs, in order (spec 0054, AC-27; spec 0056, AC-20 adds Templates and Log). */
export const emailTabs: readonly SubNavItem[] = Object.values(emailNav);

/** One app email template (spec 0056, AC-20): under Email, opened from the Templates tab with `?key=`, not a tab itself. */
export const emailTemplatePage = {
  label: "Template",
  title: pages.emailTemplate.title,
  route: pages.emailTemplate.path,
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
    title: pages.functionRuns.title,
    route: pages.functionRuns.path,
  },
  logs: {
    label: "Logs",
    title: pages.functionLogs.title,
    route: pages.functionLogs.path,
  },
  triggers: {
    label: "Triggers",
    title: pages.functionTriggers.title,
    route: pages.functionTriggers.path,
  },
  invoke: {
    label: "Invoke",
    title: pages.functionInvoke.title,
    route: pages.functionInvoke.path,
  },
  github: {
    label: "GitHub",
    title: pages.functionGitHub.title,
    route: pages.functionGitHub.path,
  },
  settings: {
    label: "Settings",
    title: pages.functionSettings.title,
    route: pages.functionSettings.path,
  },
} as const satisfies Record<string, SubNavItem>;

/** The tabs of one function, in order (spec 0068, AC-3). */
export const functionTabs: readonly SubNavItem[] = Object.values(functionsNav);

/**
 * The tabs of one site (spec 0090, AC-3): Deployments on the landing route with `?site=`, then Previews, Environment,
 * GitHub and Settings, which also take `?site=`. The landing is the rail item itself.
 */
export const sitesNav = {
  deployments: {
    label: "Deployments",
    title: serviceNav.sites.title,
    route: serviceNav.sites.route,
  },
  previews: {
    label: "Previews",
    title: pages.sitePreviews.title,
    route: pages.sitePreviews.path,
  },
  environment: {
    label: "Environment",
    title: pages.siteEnvironment.title,
    route: pages.siteEnvironment.path,
  },
  github: {
    label: "GitHub",
    title: pages.siteGitHub.title,
    route: pages.siteGitHub.path,
  },
  settings: {
    label: "Settings",
    title: pages.siteSettings.title,
    route: pages.siteSettings.path,
  },
} as const satisfies Record<string, SubNavItem>;

/** The tabs of one site, in order (spec 0090, AC-3). */
export const siteTabs: readonly SubNavItem[] = Object.values(sitesNav);

/** The project's custom domains (spec 0090, AC-12): under Sites, linked from the Sites panel's foot, not a tab. */
export const siteDomainsPage = {
  label: "Domains",
  title: pages.siteDomains.title,
  route: pages.siteDomains.path,
} as const satisfies SubNavItem;

/**
 * The AI area's tabs (spec 0080, AC-8): Agents on the landing route, then Activity, Approvals and Setup. The rail's AI
 * item stays current on each.
 */
export const aiNav = {
  agents: {
    label: "Agents",
    title: pages.ai.title,
    route: pages.ai.path,
  },
  activity: {
    label: "Activity",
    title: pages.aiActivity.title,
    route: pages.aiActivity.path,
  },
  approvals: {
    label: "Approvals",
    title: pages.approvals.title,
    route: pages.approvals.path,
  },
  setup: {
    label: "Setup",
    title: pages.aiSetup.title,
    route: pages.aiSetup.path,
  },
} as const satisfies Record<string, SubNavItem>;

/** The AI tabs, in order (spec 0080, AC-8). */
export const aiTabs: readonly SubNavItem[] = Object.values(aiNav);

/** The project's function secrets (spec 0068, AC-15): under Functions, linked from the Functions panel, not a tab. */
export const functionSecretsPage = {
  label: "Secrets",
  title: pages.functionSecrets.title,
  route: pages.functionSecrets.path,
} as const satisfies SubNavItem;

/** One page of the Settings panel (spec 0074, AC-23). */
export type SettingsNavItem = SubNavItem & { minRole?: MemberRole };

/** Project Settings, one page per section, in the panel's order; Delete project for admins only. */
export const settingsNav = {
  general: {
    label: "General",
    title: pages.settings.title,
    route: pages.settings.path,
  },
  platforms: {
    label: "Platforms",
    title: pages.settingsPlatforms.title,
    route: pages.settingsPlatforms.path,
  },
  apiKeys: {
    label: "API keys",
    title: pages.settingsApiKeys.title,
    route: pages.settingsApiKeys.path,
  },
  signingKeys: {
    label: "Signing keys",
    title: pages.settingsSigningKeys.title,
    route: pages.settingsSigningKeys.path,
  },
  members: {
    label: "Members",
    title: pages.settingsMembers.title,
    route: pages.settingsMembers.path,
  },
  export: {
    label: "Export",
    title: pages.settingsExport.title,
    route: pages.settingsExport.path,
  },
  delete: {
    label: "Delete project",
    title: pages.settingsDelete.title,
    route: pages.settingsDelete.path,
    minRole: "admin",
  },
} as const satisfies Record<string, SettingsNavItem>;

export const settingsNavItems: readonly SettingsNavItem[] =
  Object.values(settingsNav);

/** The sub pages of each rail item that has them, by the item's route: its tabs, then pages opened from them. */
const subNav: Record<string, readonly SubNavItem[]> = {
  [serviceNav.auth.route]: [...authNavItems, authUserPage],
  [serviceNav.database.route]: Object.values(databaseNav),
  [serviceNav.storage.route]: storageTabs,
  [serviceNav.functions.route]: [...functionTabs, functionSecretsPage],
  [serviceNav.sites.route]: [...siteTabs, siteDomainsPage],
  [serviceNav.email.route]: [...emailTabs, emailTemplatePage],
  [serviceNav.ai.route]: aiTabs,
  [serviceNav.settings.route]: settingsNavItems,
};

export const kitTitle = pages.kit.title;
export const notFoundTitle = notFoundPage.title;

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
