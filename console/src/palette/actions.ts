import type { MemberRole } from "@/auth/roles";
import type { PageArea, PageKey } from "@/router/pages";

/** The kinds of named resource the palette searches in a project (spec 0088, AC-6). */
export type ResourceKind =
  | "database"
  | "table"
  | "bucket"
  | "function"
  | "site"
  | "email_template"
  | "webhook";

/** Where an action runs: in place (the palette or a component that is always mounted), or on a page. */
export type ActionScope = "any" | "project";

/** One palette action (spec 0088, AC-8). Data only: the component that runs it consumes its intent. */
export type PaletteAction = {
  /** What the item reads. Destructive ones end with "…". */
  text: string;
  /** More words that find it. */
  keywords: readonly string[];
  /** `any`: listed everywhere in the console frame; `project`: only inside a project. */
  scope: ActionScope;
  /** The lowest role that sees it, the same gate its page uses. */
  minRole: MemberRole;
  /** The resource it acts on, chosen in the palette's second step (AC-14). */
  target?: ResourceKind;
  /**
   * How the target reaches its page: in the address (`?table=`, the default) or only in the intent, for a page that
   * lists every resource of the kind (the Webhooks list).
   */
  targetIn?: "address" | "intent";
  /** Opens a confirm that deletes or ends something (AC-17). */
  destructive?: true;
  /** The area it belongs to, so the current area's actions come first (AC-9). */
  area?: PageArea | "instance";
  /**
   * The page whose component runs it, or `place` for an action the palette or an always mounted component runs
   * without a move. A target action's page is reached with the target's parameter (`?table=`).
   */
  page: PageKey | "place";
  /** A shortcut shown beside it (only ⌘B). */
  shortcut?: string;
};

const action = <T extends PaletteAction>(value: T) => value;

/**
 * Every palette action, in catalog order (spec 0088, "The action catalog"). Each `minRole` is the gate the owning
 * component uses; when they differ the page wins and this follows it.
 */
const catalog = {
  "theme.system": action({
    text: "Use system theme",
    keywords: ["theme", "appearance", "auto", "os"],
    scope: "any",
    minRole: "viewer",
    page: "place",
  }),
  "theme.light": action({
    text: "Use light theme",
    keywords: ["theme", "appearance", "day"],
    scope: "any",
    minRole: "viewer",
    page: "place",
  }),
  "theme.dark": action({
    text: "Use dark theme",
    keywords: ["theme", "appearance", "night"],
    scope: "any",
    minRole: "viewer",
    page: "place",
  }),
  "sidebar.toggle": action({
    text: "Toggle sidebar",
    keywords: ["navigation", "collapse", "expand", "menu", "rail"],
    scope: "any",
    minRole: "viewer",
    page: "place",
    shortcut: "B",
  }),
  "account.change_password": action({
    text: "Change password",
    keywords: ["account", "security"],
    scope: "any",
    minRole: "viewer",
    page: "place",
  }),
  "account.sign_out": action({
    text: "Sign out",
    keywords: ["account", "log out", "logout"],
    scope: "any",
    minRole: "viewer",
    page: "place",
  }),
  "account.sign_out_everywhere": action({
    text: "Sign out everywhere…",
    keywords: ["account", "log out", "sessions", "devices"],
    scope: "any",
    minRole: "viewer",
    page: "place",
  }),
  // Spec 0102, AC-2: the issue forms on GitHub, in a new tab.
  "feedback.report": action({
    text: "Report a problem",
    keywords: ["feedback", "bug", "issue", "help", "idea", "github"],
    scope: "any",
    minRole: "viewer",
    page: "place",
  }),
  "project.copy_id": action({
    text: "Copy project ID",
    keywords: ["clipboard", "prj"],
    scope: "project",
    minRole: "viewer",
    page: "place",
  }),
  "project.new": action({
    text: "New project",
    keywords: ["create", "add"],
    scope: "any",
    minRole: "developer",
    area: "instance",
    page: "place",
  }),
  "members.invite": action({
    text: "Invite member",
    keywords: ["add", "people", "team", "invitation"],
    scope: "any",
    minRole: "admin",
    area: "instance",
    page: "members",
  }),
  "backups.open": action({
    text: "Backups",
    keywords: ["backup", "restore", "disaster", "instance", "settings"],
    scope: "any",
    minRole: "admin",
    area: "instance",
    page: "instanceSettings",
  }),
  // Spec 0095, AC-5: Instance settings, Updates.
  "updates.open": action({
    text: "Updates",
    keywords: ["update", "upgrade", "version", "release"],
    scope: "any",
    minRole: "admin",
    area: "instance",
    page: "instanceSettings",
  }),
  "backups.back_up_now": action({
    text: "Back up now",
    keywords: ["backup", "snapshot", "instance"],
    scope: "any",
    minRole: "admin",
    area: "instance",
    page: "instanceSettings",
  }),
  // Spec 0094, AC-26: the Databases page's Create database.
  "database.create": action({
    text: "Create database",
    keywords: ["new", "add", "database", "postgres", "schema"],
    scope: "project",
    minRole: "developer",
    area: "database",
    page: "databases",
  }),
  "database.new_table": action({
    text: "New table",
    keywords: ["create", "add", "database"],
    scope: "project",
    minRole: "developer",
    area: "database",
    page: "database",
  }),
  "database.add_column": action({
    text: "Add column",
    keywords: ["create", "new", "field", "database", "schema"],
    scope: "project",
    minRole: "developer",
    target: "table",
    area: "database",
    page: "databaseSchema",
  }),
  "database.add_index": action({
    text: "Add index",
    keywords: ["create", "new", "database", "unique"],
    scope: "project",
    minRole: "developer",
    target: "table",
    area: "database",
    page: "databaseIndexes",
  }),
  "database.insert_row": action({
    text: "Insert row",
    keywords: ["create", "new", "add", "record", "database"],
    scope: "project",
    minRole: "developer",
    target: "table",
    area: "database",
    page: "database",
  }),
  "database.rename_table": action({
    text: "Rename table",
    keywords: ["database", "name"],
    scope: "project",
    minRole: "developer",
    target: "table",
    area: "database",
    page: "databaseSchema",
  }),
  "database.drop_table": action({
    text: "Drop table…",
    keywords: ["delete", "remove", "database"],
    scope: "project",
    minRole: "developer",
    target: "table",
    destructive: true,
    area: "database",
    page: "databaseSchema",
  }),
  "database.backups": action({
    text: "Database backups",
    keywords: ["backup", "restore", "snapshot", "database"],
    scope: "project",
    minRole: "viewer",
    area: "database",
    page: "databaseBackups",
  }),
  "storage.new_bucket": action({
    text: "New bucket",
    keywords: ["create", "add", "storage", "files"],
    scope: "project",
    minRole: "developer",
    area: "storage",
    page: "storage",
  }),
  "storage.upload": action({
    text: "Upload files",
    keywords: ["add", "storage", "file", "image"],
    scope: "project",
    minRole: "developer",
    target: "bucket",
    area: "storage",
    page: "storage",
  }),
  "storage.delete_bucket": action({
    text: "Delete bucket…",
    keywords: ["remove", "storage"],
    scope: "project",
    minRole: "developer",
    target: "bucket",
    destructive: true,
    area: "storage",
    page: "storageSettings",
  }),
  "functions.new": action({
    text: "New function",
    keywords: ["create", "add", "functions", "code"],
    scope: "project",
    minRole: "developer",
    area: "functions",
    page: "functions",
  }),
  "functions.deploy": action({
    text: "Deploy function",
    keywords: ["upload", "release", "functions", "code"],
    scope: "project",
    minRole: "developer",
    target: "function",
    area: "functions",
    page: "functions",
  }),
  "functions.add_trigger": action({
    text: "Add trigger",
    keywords: ["create", "new", "cron", "schedule", "event", "functions"],
    scope: "project",
    minRole: "developer",
    target: "function",
    area: "functions",
    page: "functionTriggers",
  }),
  "functions.add_secret": action({
    text: "Add secret",
    keywords: ["create", "new", "environment", "env", "functions"],
    scope: "project",
    minRole: "developer",
    area: "functions",
    page: "functionSecrets",
  }),
  "functions.delete": action({
    text: "Delete function…",
    keywords: ["remove", "functions"],
    scope: "project",
    minRole: "developer",
    target: "function",
    destructive: true,
    area: "functions",
    page: "functionSettings",
  }),
  // Spec 0090, AC-14: the Sites area's dialogs.
  "sites.new": action({
    text: "New site",
    keywords: [
      "create",
      "add",
      "sites",
      "website",
      "frontend",
      "static",
      "next.js",
    ],
    scope: "project",
    minRole: "developer",
    area: "sites",
    page: "sites",
  }),
  "sites.deploy": action({
    text: "Deploy to site",
    keywords: ["upload", "release", "sites", "zip", "website"],
    scope: "project",
    minRole: "developer",
    target: "site",
    area: "sites",
    page: "sites",
  }),
  "sites.add_domain": action({
    text: "Add custom domain",
    keywords: ["create", "new", "domain", "dns", "sites", "hostname"],
    scope: "project",
    minRole: "developer",
    area: "sites",
    page: "siteDomains",
  }),
  "email.new_template": action({
    text: "New email template",
    keywords: ["create", "add", "email"],
    scope: "project",
    minRole: "developer",
    area: "email",
    page: "emailTemplates",
  }),
  "email.new_topic": action({
    text: "New email topic",
    keywords: ["create", "add", "email", "list", "newsletter"],
    scope: "project",
    minRole: "developer",
    area: "email",
    page: "emailTopics",
  }),
  "email.delete_template": action({
    text: "Delete email template…",
    keywords: ["remove", "email"],
    scope: "project",
    minRole: "developer",
    target: "email_template",
    destructive: true,
    area: "email",
    page: "emailTemplate",
  }),
  "webhooks.add": action({
    text: "Add webhook",
    keywords: ["create", "new", "endpoint", "webhooks"],
    scope: "project",
    minRole: "developer",
    area: "webhooks",
    page: "webhooks",
  }),
  "webhooks.send_test": action({
    text: "Send test event",
    keywords: ["webhooks", "ping", "try"],
    scope: "project",
    minRole: "developer",
    target: "webhook",
    area: "webhooks",
    page: "webhooks",
  }),
  "webhooks.rotate_secret": action({
    text: "Rotate webhook secret",
    keywords: ["webhooks", "roll", "signing"],
    scope: "project",
    minRole: "developer",
    target: "webhook",
    targetIn: "intent",
    area: "webhooks",
    page: "webhooks",
  }),
  "webhooks.delete": action({
    text: "Delete webhook…",
    keywords: ["remove", "webhooks", "endpoint"],
    scope: "project",
    minRole: "developer",
    target: "webhook",
    targetIn: "intent",
    destructive: true,
    area: "webhooks",
    page: "webhooks",
  }),
  "realtime.add_rule": action({
    text: "Add room rule",
    keywords: ["create", "new", "realtime", "presence", "broadcast"],
    scope: "project",
    minRole: "developer",
    area: "realtime",
    page: "realtime",
  }),
  "ai.issue_token": action({
    text: "Issue agent token",
    keywords: ["create", "new", "ai", "mcp", "agent"],
    scope: "project",
    minRole: "developer",
    area: "ai",
    page: "ai",
  }),
  "settings.add_platform": action({
    text: "Add platform",
    keywords: ["create", "new", "settings", "web", "ios", "android", "origin"],
    scope: "project",
    minRole: "developer",
    area: "settings",
    page: "settingsPlatforms",
  }),
  "settings.create_api_key": action({
    text: "Create API key",
    keywords: ["new", "add", "settings", "secret", "server"],
    scope: "project",
    minRole: "developer",
    area: "settings",
    page: "settingsApiKeys",
  }),
  "settings.rotate_signing_key": action({
    text: "Rotate signing key",
    keywords: ["settings", "jwt", "roll"],
    scope: "project",
    minRole: "developer",
    area: "settings",
    page: "settingsSigningKeys",
  }),
  "settings.rename_project": action({
    text: "Rename project",
    keywords: ["settings", "name", "general"],
    scope: "project",
    minRole: "developer",
    area: "settings",
    page: "settings",
  }),
  // Spec 0098, AC-7: every role, because every read of the export is a viewer's.
  "settings.export_config": action({
    text: "Export orvano.json",
    keywords: ["settings", "config", "as code", "pull", "download", "git"],
    scope: "project",
    minRole: "viewer",
    area: "settings",
    page: "settingsExport",
  }),
  "settings.delete_project": action({
    text: "Delete project…",
    keywords: ["remove", "settings"],
    scope: "project",
    minRole: "admin",
    destructive: true,
    area: "settings",
    page: "settingsDelete",
  }),
} as const satisfies Record<string, PaletteAction>;

export type PaletteActionId = keyof typeof catalog;

/**
 * Every palette action, in catalog order (spec 0088, "The action catalog"). Each `minRole` is the gate the owning
 * component uses; when they differ the page wins and this follows it.
 */
export const paletteActions: Record<PaletteActionId, PaletteAction> = catalog;

export const paletteActionIds = Object.keys(
  paletteActions,
) as PaletteActionId[];
