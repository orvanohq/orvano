/**
 * Every console page, once (spec 0074, "Files and folders"). Data only: no React and no icons, so `vite.config.ts`
 * can read it to write one `<path>/index.html` per page with its title, and the router, `nav.ts` and the page
 * effects read the same entries. A page here without a route, or a route without a page, fails the type check.
 */

/** Which frame draws the page: the signed in shell, the centered entry card, or nothing (spec 0010). */
export type PageFrame = "console" | "entry";

/** Which list the main navigation shows on the page (spec 0003, "Layout ownership"). */
export type PageRail = "instance" | "service" | "none";

/** The project area a page belongs to: the key of its `serviceNav` item in `src/shell/nav.ts`. */
export type PageArea =
  | "overview"
  | "auth"
  | "database"
  | "storage"
  | "realtime"
  | "functions"
  | "sites"
  | "webhooks"
  | "email"
  | "ai"
  | "logs"
  | "settings";

/** The secondary panel a page shows beside its content (spec 0074, AC-14 and AC-21). */
export type PagePanel =
  "database" | "storage" | "functions" | "sites" | "settings";

export type PageEntry = {
  /** The address without the `/console` base path, with its trailing slash. */
  path: "/" | `/${string}/`;
  /** The page `<title>` before ` · Orvano`, and what the route announcer reads. */
  title: string;
  frame: PageFrame;
  rail: PageRail;
  /** Project pages only: the area whose landing page the project switcher opens. */
  area?: PageArea;
  /** Pages that sit beside a secondary panel, so the sidebar folds to the rail and the panel column shows. */
  panel?: PagePanel;
  /** A placeholder page: shown by the dev server only (spec 0074, AC-19). */
  stub?: boolean;
};

const instance = (path: PageEntry["path"], title: string): PageEntry => ({
  path,
  title,
  frame: "console",
  rail: "instance",
});

const project = (
  path: `/project/${string}/`,
  title: string,
  area: PageArea,
  extra: Pick<PageEntry, "panel" | "stub"> = {},
): PageEntry => ({
  path,
  title,
  frame: "console",
  rail: "service",
  area,
  ...extra,
});

const entry = (path: `/${string}/`, title: string): PageEntry => ({
  path,
  title,
  frame: "entry",
  rail: "none",
});

const database = { panel: "database" } as const;
const storage = { panel: "storage" } as const;
const functions = { panel: "functions" } as const;
const sites = { panel: "sites" } as const;
const settings = { panel: "settings" } as const;

export const pages = {
  // Instance pages (spec 0003).
  projects: instance("/", "Projects"),
  members: instance("/members/", "Members"),
  auditLog: instance("/audit-log/", "Audit log"),
  instanceSettings: instance("/settings/", "Instance settings"),
  // Spec 0091: the setup check, with the top bar and no navigation list, like the kit.
  setupCheck: {
    path: "/setup-check/",
    title: "Setup check",
    frame: "console",
    rail: "none",
  },
  kit: {
    path: "/kit/",
    title: "Base components",
    frame: "console",
    rail: "none",
  },

  // Project pages, in the navigation's order.
  overview: project("/project/overview/", "Overview", "overview"),
  authUsers: project("/project/auth/", "Auth users", "auth"),
  authSignInMethods: project(
    "/project/auth/sign-in-methods/",
    "Sign in methods",
    "auth",
  ),
  authEmails: project("/project/auth/emails/", "Auth emails", "auth"),
  authSecurity: project("/project/auth/security/", "Auth security", "auth"),
  authUser: project("/project/auth/user/", "Auth user", "auth"),
  // Spec 0094, AC-26: the Database area opens on the project's databases; `?database=` picks one for the pages below.
  databases: project("/project/databases/", "Databases", "database"),
  database: project("/project/database/", "Database", "database", database),
  databaseSchema: project(
    "/project/database/schema/",
    "Table schema",
    "database",
    database,
  ),
  databasePermissions: project(
    "/project/database/permissions/",
    "Table permissions",
    "database",
    database,
  ),
  databaseIndexes: project(
    "/project/database/indexes/",
    "Table indexes",
    "database",
    database,
  ),
  databaseMigrations: project(
    "/project/database/migrations/",
    "Migrations",
    "database",
    database,
  ),
  databaseSql: project(
    "/project/database/sql/",
    "SQL console",
    "database",
    database,
  ),
  // Spec 0092, AC-21: the project's database backups and its restore; project wide, so linked from the Databases
  // page, without the Tables panel (spec 0094, AC-26).
  databaseBackups: project(
    "/project/databases/backups/",
    "Database backups",
    "database",
  ),
  storage: project("/project/storage/", "Storage", "storage", storage),
  storageRules: project(
    "/project/storage/rules/",
    "Bucket rules",
    "storage",
    storage,
  ),
  storageSettings: project(
    "/project/storage/settings/",
    "Bucket settings",
    "storage",
    storage,
  ),
  realtime: project("/project/realtime/", "Realtime", "realtime"),
  functions: project(
    "/project/functions/",
    "Functions",
    "functions",
    functions,
  ),
  functionRuns: project(
    "/project/functions/runs/",
    "Function runs",
    "functions",
    functions,
  ),
  functionLogs: project(
    "/project/functions/logs/",
    "Function logs",
    "functions",
    functions,
  ),
  functionTriggers: project(
    "/project/functions/triggers/",
    "Function triggers",
    "functions",
    functions,
  ),
  functionInvoke: project(
    "/project/functions/invoke/",
    "Invoke a function",
    "functions",
    functions,
  ),
  functionGitHub: project(
    "/project/functions/github/",
    "Function GitHub link",
    "functions",
    functions,
  ),
  functionSettings: project(
    "/project/functions/settings/",
    "Function settings",
    "functions",
    functions,
  ),
  functionSecrets: project(
    "/project/functions/secrets/",
    "Function secrets",
    "functions",
    functions,
  ),
  // Spec 0090: the Sites area, the site tabs and the project's custom domains.
  sites: project("/project/sites/", "Sites", "sites", sites),
  sitePreviews: project(
    "/project/sites/previews/",
    "Site previews",
    "sites",
    sites,
  ),
  siteEnvironment: project(
    "/project/sites/environment/",
    "Site environment",
    "sites",
    sites,
  ),
  siteGitHub: project(
    "/project/sites/github/",
    "Site GitHub link",
    "sites",
    sites,
  ),
  siteSettings: project(
    "/project/sites/settings/",
    "Site settings",
    "sites",
    sites,
  ),
  siteDomains: project(
    "/project/sites/domains/",
    "Custom domains",
    "sites",
    sites,
  ),
  webhooks: project("/project/webhooks/", "Webhooks", "webhooks"),
  email: project("/project/email/", "Email", "email"),
  emailTemplates: project(
    "/project/email/templates/",
    "Email templates",
    "email",
  ),
  emailTopics: project("/project/email/topics/", "Email topics", "email"),
  emailLog: project("/project/email/log/", "Email log", "email"),
  emailSmtp: project("/project/email/smtp/", "Project SMTP", "email"),
  emailTemplate: project("/project/email/template/", "Email template", "email"),
  // Spec 0080: the AI area, four tabs joined by one strip.
  ai: project("/project/ai/", "AI agents", "ai"),
  aiActivity: project("/project/ai/activity/", "Agent activity", "ai"),
  approvals: project("/project/ai/approvals/", "Approvals", "ai"),
  aiSetup: project("/project/ai/setup/", "MCP setup", "ai"),
  logs: project("/project/logs/", "Logs", "logs"),
  // Spec 0074, AC-23: project Settings is a panel area with one page per section.
  settings: project("/project/settings/", "Settings", "settings", settings),
  settingsPlatforms: project(
    "/project/settings/platforms/",
    "Platforms",
    "settings",
    settings,
  ),
  settingsApiKeys: project(
    "/project/settings/api-keys/",
    "API keys",
    "settings",
    settings,
  ),
  // Spec 0080, AC-10: the old address of the agent token list, now only a redirect to the AI area's Agents tab.
  settingsAgentTokens: project(
    "/project/settings/agent-tokens/",
    "Agent tokens",
    "ai",
  ),
  settingsSigningKeys: project(
    "/project/settings/signing-keys/",
    "Signing keys",
    "settings",
    settings,
  ),
  settingsMembers: project(
    "/project/settings/members/",
    "Project members",
    "settings",
    settings,
  ),
  // The orvano.json export (spec 0098).
  settingsExport: project(
    "/project/settings/export/",
    "Export",
    "settings",
    settings,
  ),
  settingsDelete: project(
    "/project/settings/delete/",
    "Delete project",
    "settings",
    settings,
  ),

  // Entry pages (spec 0010): their own frame, no navigation.
  setup: entry("/setup/", "Set up Orvano"),
  signIn: entry("/sign-in/", "Sign in"),
  invite: entry("/invite/", "Join"),
  forgotPassword: entry("/forgot-password/", "Reset your password"),
  resetPassword: entry("/reset-password/", "Choose a new password"),
  device: entry("/device/", "Approve a CLI sign in"),
  authorize: entry("/authorize/", "Connect an agent"),
  unsubscribe: entry("/unsubscribe/", "Unsubscribe"),
} as const satisfies Record<string, PageEntry>;

export type PageKey = keyof typeof pages;

/** What an address that is no page shows: the console frame, no navigation (spec 0003, "Not found"). */
export const notFoundPage: PageEntry = {
  path: "/",
  title: "Page not found",
  frame: "console",
  rail: "none",
};

/** The text of `<title>` for a page. */
export function documentTitle(title: string): string {
  return `${title} · Orvano`;
}
