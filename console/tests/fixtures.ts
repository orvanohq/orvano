import { test as base, type Page, type Route } from "@playwright/test";

import type {
  AuthTemplate,
  BackupStatus,
  FunctionRuntime,
  GitHubAppStatus,
  McpSetup,
  AuthTemplateList,
  ColumnModel,
  DatabaseId,
  DatabaseInfo,
  Member,
  Migration,
  MigrationId,
  OAuthProvider,
  Project,
  ProjectUsage,
  RealtimeStats,
  Schema,
  SecuritySettings,
  Session,
  SignInMethods,
  SmtpSettings,
  TableModel,
  User,
  WebhookEventType,
  SetupCheckItem,
  SetupCheckReport,
  UpdateStatusReport,
} from "@orvano/management";
import type { FieldProblem, Page as ApiPage } from "orvano";

export { expect } from "@playwright/test";

/** A signed in admin whose organization exists. */
export const signedIn: Session = {
  session: {
    id: "ses_01jf8k2m4q0000000000000000",
    kind: "console",
    created_at: "2026-12-01T10:00:00.000000Z",
    last_seen_at: "2026-12-01T10:00:00.000000Z",
    idle_expires_at: "2026-12-08T10:00:00.000000Z",
    expires_at: "2026-12-31T10:00:00.000000Z",
  },
  account: {
    id: "acc_01jf8k2m4q0000000000000000",
    email: "ada@example.com",
    name: "Ada Lovelace",
    created_at: "2026-12-01T10:00:00.000000Z",
  },
  organization: {
    id: "org_01jf8k2m4q0000000000000000",
    name: "Acme",
    slug: "acme",
  },
  role: "admin",
  access: "member",
  csrf_token: "csrf-token-for-tests",
};

/** The signed in admin as a member (spec 0011). */
export const adminMember: Member = {
  id: "mem_01jf8k2m4q0000000000000000",
  account_id: signedIn.account.id,
  email: signedIn.account.email,
  name: signedIn.account.name,
  role: "admin",
  created_at: "2026-12-01T10:00:00.000000Z",
  updated_at: "2026-12-01T10:00:00.000000Z",
  last_seen_at: "2026-12-01T10:00:00.000000Z",
};

/** The project every project page test opens (spec 0012). */
export const sampleProject: Project = {
  id: "prj_01jf8k2m4q0000000000000000",
  organization_id: "org_01jf8k2m4q0000000000000000",
  name: "recipes-prod",
  created_at: "2026-12-01T10:00:00.000000Z",
  updated_at: "2026-12-01T10:00:00.000000Z",
};

/** A page of a list endpoint. */
export function page<T>(
  data: T[],
  next_cursor: string | null = null,
): ApiPage<T> {
  return { data, next_cursor };
}

/** `GET /v1/email/smtp` once saved (spec 0017, AC-1). */
export const savedSmtpSettings: SmtpSettings = {
  configured: true,
  host: "smtp.example.com",
  port: 587,
  security: "starttls",
  username: "mailer",
  has_password: true,
  from_address: "auth@example.com",
  from_name: "Orvano",
  updated_at: "2026-12-06T10:00:00.000000Z",
};

/** `GET /v1/email/smtp` before any save (spec 0017, AC-1). */
export const noSmtpSettings: SmtpSettings = {
  configured: false,
  host: null,
  port: null,
  security: null,
  username: null,
  has_password: false,
  from_address: null,
  from_name: null,
  updated_at: null,
};

function template(
  kind: string,
  required: "link" | "code",
  subject: string,
): AuthTemplate {
  return {
    kind,
    subject,
    html: `<p>Hello {{email}}, use {{${required}}} within {{expires_in}}.</p>`,
    text: `Hello {{email}}, use {{${required}}} within {{expires_in}}.`,
    customized: false,
    updated_at: null,
    variables: [
      { name: required, required: true },
      { name: "app_name", required: false },
      { name: "email", required: false },
      { name: "expires_in", required: false },
      { name: "expires_in_minutes", required: false },
    ],
  };
}

/** A project's auth security settings (spec 0026): the defaults, with one limit on a custom 20 minute window. */
export const sampleSecurity: SecuritySettings = {
  limits: {
    sign_in_per_ip: { max: 30, window_seconds: 300, is_default: true },
    sign_up_per_ip: { max: 20, window_seconds: 3600, is_default: true },
    sign_up_per_email: { max: 5, window_seconds: 3600, is_default: true },
    email_per_ip: { max: 20, window_seconds: 3600, is_default: true },
    email_per_email: { max: 5, window_seconds: 3600, is_default: true },
    passcode_per_email: { max: 10, window_seconds: 1200, is_default: false },
    oauth_start_per_ip: { max: 30, window_seconds: 300, is_default: true },
  },
  sign_in_lock: { max_failures: 5, window_seconds: 900, is_default: true },
  password_min_length: { value: 8, is_default: true },
  breached_password_check: { value: true, is_default: true, available: true },
  updated_at: "2026-12-06T10:00:00.000000Z",
};

/** One user of `sampleProject` (spec 0027): a verified email, a password, one label and a Google account. */
export const sampleUser: User = {
  id: "usr_01jf8k2m4q0000000000000001",
  project_id: "prj_01jf8k2m4q0000000000000000",
  email: "grace@users.example.com",
  email_verified: true,
  email_verified_at: "2026-12-02T10:00:00.000000Z",
  has_password: true,
  labels: ["pro"],
  created_at: "2026-12-02T09:00:00.000000Z",
  updated_at: "2026-12-02T10:00:00.000000Z",
  identities: [
    {
      id: "idn_01jf8k2m4q0000000000000001",
      provider: "google",
      email: "grace@users.example.com",
      name: "Grace Hopper",
      created_at: "2026-12-03T09:00:00.000000Z",
      last_sign_in_at: "2026-12-05T09:00:00.000000Z",
    },
  ],
  blocked: false,
  blocked_at: null,
  last_sign_in_at: "2026-12-05T09:00:00.000000Z",
  password_changed_at: "2026-12-02T11:00:00.000000Z",
};

/** `GET /v1/auth/sign_in_methods` before any change (spec 0027, AC-12): every switch on. */
export const sampleSignInMethods: SignInMethods = {
  password: true,
  magic_link: true,
  passcode: true,
  sign_up: true,
  updated_at: null,
};

/** A provider before any save (spec 0022, AC-1). */
export function unconfiguredProvider(
  provider: "google" | "apple",
): OAuthProvider {
  return {
    provider,
    configured: false,
    enabled: false,
    client_id: null,
    apple_team_id: null,
    apple_key_id: null,
    native_client_ids: [],
    has_secret: false,
    callback_url: `http://localhost:3100/auth/oauth/${provider}/callback`,
    created_at: null,
    updated_at: null,
  };
}

/** `GET /v1/email/auth_templates` with the four defaults and SMTP set up (spec 0017, AC-7). */
export const sampleTemplates: AuthTemplateList = {
  templates: [
    template("verification", "link", "Confirm your email for {{app_name}}"),
    template("magic_link", "link", "Your sign in link for {{app_name}}"),
    template("passcode", "code", "Your {{app_name}} code: {{code}}"),
    template("password_reset", "link", "Reset your {{app_name}} password"),
  ],
  smtp_configured: true,
};

/**
 * One database of the project (spec 0094, AC-1): `default` carries the project's own ID suffix and the project's
 * `created_at`; any other gets a made up `dbs_` ID from its name.
 */
export function databaseInfo(
  name: string,
  overrides: Partial<DatabaseInfo> = {},
): DatabaseInfo {
  const suffix =
    name === "default"
      ? sampleProject.id.slice(4)
      : `01k${name.replace(/[^0-9a-hjkmnp-tv-z]/g, "0")}`
          .padEnd(26, "0")
          .slice(0, 26);
  return {
    id: `dbs_${suffix}` as DatabaseId,
    name,
    type: "postgres",
    default: name === "default",
    table_count: 0,
    created_at:
      name === "default" ? sampleProject.created_at : "2026-12-01T10:00:00Z",
    ...overrides,
  };
}

/** `GET /v1/db/default/schema` before any migration (spec 0028, AC-14). */
export const emptySchema: Schema = { version: 0, updated_at: null, tables: [] };

/** The four system columns every table starts with (spec 0028, AC-2). */
export const systemColumns: ColumnModel[] = [
  {
    name: "id",
    type: "uuid",
    required: true,
    default: null,
    values: null,
    references: null,
    on_delete: null,
    system: true,
  },
  {
    name: "created_at",
    type: "datetime",
    required: true,
    default: "now",
    values: null,
    references: null,
    on_delete: null,
    system: true,
  },
  {
    name: "updated_at",
    type: "datetime",
    required: true,
    default: "now",
    values: null,
    references: null,
    on_delete: null,
    system: true,
  },
  {
    name: "owner_id",
    type: "uuid",
    required: false,
    default: null,
    values: null,
    references: null,
    on_delete: null,
    system: true,
  },
];

/** A column a person added, with the fields `schema.get` answers. */
export function column(
  name: string,
  type: string,
  extra: Partial<ColumnModel> = {},
): ColumnModel {
  return {
    name,
    type,
    required: false,
    default: null,
    values: null,
    references: null,
    on_delete: null,
    system: false,
    ...extra,
  };
}

/** A table with the system columns and index, then `columns`. */
export function table(
  name: string,
  columns: ColumnModel[] = [],
  extra: Partial<TableModel> = {},
): TableModel {
  return {
    name,
    columns: [...systemColumns, ...columns],
    indexes: [
      { name: `${name}_pkey`, columns: ["id"], unique: true, system: true },
    ],
    rules: { read: [], create: [], update: [], delete: [] },
    ...extra,
  };
}

/** A schema at version 4 with `authors` and `posts` (spec 0034's test scenarios). */
export const sampleSchema: Schema = {
  version: 4,
  updated_at: "2026-12-08T09:00:00.000000Z",
  tables: [
    table("authors", [column("name", "text", { required: true })]),
    table(
      "posts",
      [
        column("title", "text", { required: true, default: "Untitled" }),
        column("status", "enum", {
          required: true,
          default: "draft",
          values: ["draft", "published"],
        }),
        column("author_id", "relation", {
          references: "authors",
          on_delete: "set_null",
        }),
        column("meta", "json"),
        column("slug", "text"),
      ],
      {
        indexes: [
          { name: "posts_pkey", columns: ["id"], unique: true, system: true },
          {
            name: "posts_slug_key",
            columns: ["slug"],
            unique: true,
            system: false,
          },
        ],
        rules: {
          read: ["any"],
          create: ["users"],
          update: ["owner"],
          delete: ["owner"],
        },
      },
    ),
  ],
};

/** A planned migration as `migration.plan` answers it; `extra` overrides any field. */
export function sampleMigration(extra: Partial<Migration> = {}): Migration {
  return {
    id: "mig_01jf8k2m4q0000000000000001" as MigrationId,
    status: "planned",
    stale: false,
    description: "Add column posts.subtitle",
    operations: [
      {
        type: "add_column",
        table: "posts",
        column: "subtitle",
        column_type: "text",
        required: false,
        unique: false,
      },
    ],
    sql: ['ALTER TABLE "prj_x"."posts" ADD COLUMN "subtitle" text'],
    warnings: [],
    confirm: [],
    destructive: false,
    tables: ["posts"],
    base_version: 4,
    version: null,
    planned_by: {
      type: "account",
      id: "acc_01jf8k2m4q0000000000000000",
      name: "Ada Admin",
    },
    applied_by: null,
    created_at: "2026-12-08T09:30:00.000000Z",
    expires_at: "2026-12-09T09:30:00.000000Z",
    applied_at: null,
    pending_approval: null,
    ...extra,
  };
}

/** The same migration once applied at version 5. */
export function appliedMigration(extra: Partial<Migration> = {}): Migration {
  return sampleMigration({
    status: "applied",
    version: 5,
    applied_by: {
      type: "account",
      id: "acc_01jf8k2m4q0000000000000000",
      name: "Ada Admin",
    },
    applied_at: "2026-12-08T09:31:00.000000Z",
    ...extra,
  });
}

/** A canned answer: a JSON body with a status and headers, a network failure, or a problem. */
export type Answer =
  | { status: number; body?: unknown; headers?: Record<string, string> }
  | "network";

export function problem(
  status: number,
  code: string,
  detail: string,
  extra: { hint?: string; errors?: FieldProblem[] } = {},
  headers: Record<string, string> = {},
): Answer {
  return {
    status,
    headers: { "Content-Type": "application/problem+json", ...headers },
    body: {
      type: `https://orvano.dev/errors/${code}`,
      title: code,
      status,
      code,
      detail,
      hint: "A hint.",
      docs_url: "https://orvano.dev/docs/api/errors/",
      request_id: "req_01jf8k2m4q0000000000000000",
      ...extra,
    },
  };
}

export const unauthorized = problem(
  401,
  "auth.required",
  "This call needs a signed in caller.",
);

/**
 * Mocks `/v1` for a page (spec 0010, "console/tests"): every page test starts signed in, with the instance claimed.
 * A test sets `answers` per `METHOD /path` before it navigates; an answer may be a list, used in turn and then the
 * last one kept. A key with the query string (`METHOD /path?a=b`, as the browser encodes it) wins over the bare one.
 * Every request is recorded with its headers and body.
 */
/** No live connections (spec 0050): the Realtime page's default count. */
export const zeroStats: RealtimeStats = {
  connections: 0,
  callers: { users: 0, guests: 0, api_keys: 0, agents: 0 },
  subscriptions: 0,
  presence_members: 0,
  scope: "process",
  measured_at: "2026-12-10T12:04:31.000000Z",
};

/** A few of the types `webhook_event_type.list` answers (spec 0057, AC-5), in the server's order. */
export const sampleEventTypes: WebhookEventType[] = [
  {
    type: "db.row.created",
    summary: "A row was inserted into a table.",
    resource: "table",
    topic: "db.<table>.created",
  },
  {
    type: "storage.file.created",
    summary: "A file was uploaded to a bucket.",
    resource: "bucket",
    topic: "storage.<bucket>.created",
  },
  {
    type: "user.created",
    summary: "An end user signed up or was created.",
    resource: null,
    topic: "user.created",
  },
];

/** `GET /v1/github/app` with no App on an instance GitHub can likely reach (spec 0066, AC-4). */
/** `GET /v1/function_runtimes` (spec 0055): two runtimes. */
export const sampleRuntimes: FunctionRuntime[] = [
  {
    id: "node22",
    name: "Node.js 22",
    language: "javascript",
    version: "22",
    image: "orvano/runtime-node:22",
  },
  {
    id: "python3.13",
    name: "Python 3.13",
    language: "python",
    version: "3.13",
    image: "orvano/runtime-python:3.13",
  },
];

/** `GET /v1/mcp_setup` by default (spec 0080): MCP and its browser sign in on. */
export const sampleMcpSetup: McpSetup = {
  enabled: true,
  oauth_enabled: true,
  server_url: "https://orvano.example.com",
  url: "https://orvano.example.com/mcp",
};

/** Every hour bucket of a window ending at `until`'s hour, oldest first, each with zeros (spec 0084, AC-6). */
export function usageHours(
  window: "24h" | "7d",
  until = "2026-12-14T10:30:00Z",
): ProjectUsage["hours"] {
  const count = window === "24h" ? 24 : 168;
  const last = new Date(until);
  last.setUTCMinutes(0, 0, 0);
  return Array.from({ length: count }, (_, index) => ({
    at: new Date(last.getTime() - (count - 1 - index) * 3_600_000)
      .toISOString()
      .replace(".000Z", "Z"),
    requests: 0,
    errors: 0,
    function_runs: 0,
    function_failures: 0,
  }));
}

/** `GET /v1/usage` by default (spec 0084): a new project, nothing counted or measured yet. */
export const emptyUsage: ProjectUsage = {
  window: "24h",
  since: usageHours("24h")[0]!.at,
  until: "2026-12-14T10:30:00Z",
  requests: 0,
  errors: 0,
  function_runs: 0,
  function_failures: 0,
  hours: usageHours("24h"),
  users: null,
  storage: null,
  health: { status: "healthy", issues: [] },
  measured_at: null,
};

export const noGitHubApp: GitHubAppStatus = {
  app: null,
  webhook_url: "https://orvano.example.com/github/webhook",
  last_delivery_at: null,
  public_url_check: {
    result: "likely",
    reason: "orvano.example.com resolves to a public address.",
  },
};

/** One setup check row (spec 0091). */
export function setupCheck(
  id: string,
  status: "passed" | "attention" | "optional",
  reason: string,
  detail: string,
  extra: Partial<SetupCheckItem> = {},
): SetupCheckItem {
  return {
    id,
    required: status !== "optional" && id !== "github",
    status,
    reason,
    detail,
    records: [],
    ...extra,
  };
}

/** A setup check answer from its rows, with the totals the server counts. */
export function setupReport(checks: SetupCheckItem[]): SetupCheckReport {
  const required = checks.filter((check) => check.required);
  return {
    checked_at: "2026-12-15T10:00:00.000000Z",
    required: required.length,
    passed: required.filter((check) => check.status === "passed").length,
    checks,
  };
}

/** Every required check passed: the default answer, so the Projects notice stays away. */
export const allPassedChecks: SetupCheckReport = setupReport([
  setupCheck(
    "domain",
    "passed",
    "reaches_this_server",
    "orvano.example.com resolves to this server.",
  ),
  setupCheck(
    "https",
    "passed",
    "trusted",
    "Let's Encrypt certificate, valid until 13 February 2027. Caddy renews it on its own.",
  ),
  setupCheck(
    "function_runner",
    "passed",
    "ready",
    "orvano-executor reached Docker 27.3.1 through the socket proxy, runtime runc.",
  ),
  setupCheck(
    "database",
    "passed",
    "backup_ok",
    "PostgreSQL 17.2 connected. Nightly backup at 02:00 UTC to /opt/orvano/backups, kept 7 days. Last backup 5 hours ago.",
  ),
  setupCheck(
    "admin",
    "passed",
    "admins_present",
    "ada@example.com is the instance admin.",
  ),
  setupCheck(
    "smtp",
    "passed",
    "signed_in",
    "Orvano signed in to smtp.example.com:587 (STARTTLS).",
  ),
  setupCheck(
    "sites_dns",
    "passed",
    "wildcard_ok",
    "*.sites.example.com points to this server.",
  ),
  setupCheck(
    "github",
    "optional",
    "not_connected",
    "No GitHub App yet. Create one to deploy functions and sites on push.",
  ),
]);

/** `GET /v1/updates/status` (spec 0095): this server is up to date, so the Projects notice stays away. */
export const upToDate: UpdateStatusReport = {
  current_version: "0.4.1",
  check: "on",
  status: "up_to_date",
  reason: null,
  checked_at: "2026-12-15T09:00:00Z",
  last_error: null,
  latest: {
    version: "0.4.1",
    published_at: "2026-12-01T09:00:00Z",
    prerelease: false,
    release_url: "https://github.com/orvanohq/orvano/releases/tag/v0.4.1",
  },
  upgrade_commands: [],
};

/** A newer release is out: what the server answers then (spec 0095, AC-2). */
export function updateAvailable(version: string): UpdateStatusReport {
  return {
    ...upToDate,
    status: "update_available",
    latest: {
      version,
      published_at: "2026-12-14T09:00:00Z",
      prerelease: false,
      release_url: `https://github.com/orvanohq/orvano/releases/tag/v${version}`,
    },
    upgrade_commands: [
      `curl -fsSL https://get.orvano.dev | sudo sh -s -- --version ${version} --no-init`,
      "sudo orvano server upgrade",
    ],
  };
}

/** `GET /v1/backups/status` (spec 0092): backups on, local, no backup yet. */
export const sampleBackupStatus: BackupStatus = {
  enabled: true,
  target: "local",
  location: "/opt/orvano/backups",
  schedule: "0 2 * * *",
  time_zone: "UTC",
  retention_days: 7,
  next_run_at: "2026-12-16T02:00:00Z",
  running: null,
  last_succeeded: null,
  last_failed: null,
};

export class ApiMock {
  readonly requests: {
    method: string;
    path: string;
    /** The query string, with its `?`, or "". */
    search: string;
    headers: Record<string, string>;
    body: unknown;
  }[] = [];
  /** Requests no answer was set for: the mock said `404` `route.not_found`. */
  readonly unanswered: string[] = [];
  /**
   * Looks at every request first: an answer to give in place of the one set, `"hold"` to never answer, or `undefined` to
   * answer as set. The walk of `completeness.spec.ts` fails and holds a page's reads with it.
   */
  override:
    | ((request: {
        method: string;
        path: string;
      }) => Answer | "hold" | undefined)
    | undefined;
  private readonly answers = new Map<string, Answer[]>([
    ["GET /v1/account/session", [{ status: 200, body: signedIn }]],
    [
      "GET /v1/setup",
      [{ status: 200, body: { claimed: true, local_dev: false } }],
    ],
    ["GET /v1/members", [{ status: 200, body: page([adminMember]) }]],
    ["GET /v1/projects", [{ status: 200, body: page([sampleProject]) }]],
    [
      `GET /v1/projects/${sampleProject.id}`,
      [{ status: 200, body: sampleProject }],
    ],
    ["GET /v1/platforms", [{ status: 200, body: page([]) }]],
    ["GET /v1/api_keys", [{ status: 200, body: page([]) }]],
    ["GET /v1/agent_tokens", [{ status: 200, body: page([]) }]],
    ["GET /v1/signing_keys", [{ status: 200, body: page([]) }]],
    ["GET /v1/audit_events", [{ status: 200, body: page([]) }]],
    ["GET /v1/email/smtp", [{ status: 200, body: noSmtpSettings }]],
    ["GET /v1/github/app", [{ status: 200, body: noGitHubApp }]],
    ["GET /v1/setup/checks", [{ status: 200, body: allPassedChecks }]],
    ["GET /v1/backups/status", [{ status: 200, body: sampleBackupStatus }]],
    ["GET /v1/updates/status", [{ status: 200, body: upToDate }]],
    ["GET /v1/backups", [{ status: 200, body: page([]) }]],
    ["GET /v1/email/auth_templates", [{ status: 200, body: sampleTemplates }]],
    ["GET /v1/email/messages", [{ status: 200, body: page([]) }]],
    ["GET /v1/email/account_messages", [{ status: 200, body: page([]) }]],
    ["GET /v1/email/topics", [{ status: 200, body: page([]) }]],
    ["GET /v1/email/sends", [{ status: 200, body: page([]) }]],
    ["GET /v1/email/templates", [{ status: 200, body: page([]) }]],
    ["GET /v1/email/project_smtp", [{ status: 200, body: noSmtpSettings }]],
    ["GET /v1/auth/security_settings", [{ status: 200, body: sampleSecurity }]],
    ["GET /v1/auth/users", [{ status: 200, body: page([]) }]],
    // Spec 0094: every project has its `default` database.
    [
      "GET /v1/db/databases",
      [{ status: 200, body: page([databaseInfo("default")]) }],
    ],
    ["GET /v1/db/default/schema", [{ status: 200, body: emptySchema }]],
    [
      "GET /v1/db/default/schema/stats",
      [{ status: 200, body: { tables: [] } }],
    ],
    ["GET /v1/db/default/migrations", [{ status: 200, body: page([]) }]],
    ["GET /v1/db/backups", [{ status: 200, body: page([]) }]],
    ["GET /v1/realtime/room_rules", [{ status: 200, body: page([]) }]],
    ["GET /v1/storage/buckets", [{ status: 200, body: page([]) }]],
    ["GET /v1/realtime/stats", [{ status: 200, body: zeroStats }]],
    ["GET /v1/webhooks", [{ status: 200, body: page([]) }]],
    ["GET /v1/functions", [{ status: 200, body: page([]) }]],
    [
      "GET /v1/function_runtimes",
      [{ status: 200, body: { items: sampleRuntimes } }],
    ],
    ["GET /v1/secrets", [{ status: 200, body: page([]) }]],
    // Spec 0090: the Sites area and the Domains page.
    ["GET /v1/sites", [{ status: 200, body: page([]) }]],
    ["GET /v1/domains", [{ status: 200, body: page([]) }]],
    ["GET /v1/logs", [{ status: 200, body: page([]) }]],
    ["GET /v1/approvals", [{ status: 200, body: page([]) }]],
    ["GET /v1/mcp_setup", [{ status: 200, body: sampleMcpSetup }]],
    ["GET /v1/usage", [{ status: 200, body: emptyUsage }]],
    ["GET /v1/usage/projects", [{ status: 200, body: { data: [] } }]],
    ["GET /v1/agent_activity", [{ status: 200, body: page([]) }]],
    ["GET /v1/approvals/count", [{ status: 200, body: { pending: 0 } }]],
    [
      "GET /v1/webhooks/event_types",
      [{ status: 200, body: { data: sampleEventTypes } }],
    ],
    ["GET /v1/storage/buckets", [{ status: 200, body: page([]) }]],
    [
      `GET /v1/auth/users/${sampleUser.id}`,
      [{ status: 200, body: sampleUser }],
    ],
    [
      `GET /v1/auth/users/${sampleUser.id}/sessions`,
      [{ status: 200, body: page([]) }],
    ],
    [
      "GET /v1/auth/sign_in_methods",
      [{ status: 200, body: sampleSignInMethods }],
    ],
    [
      "GET /v1/oauth_providers",
      [
        {
          status: 200,
          body: page([
            unconfiguredProvider("google"),
            unconfiguredProvider("apple"),
          ]),
        },
      ],
    ],
  ]);

  set(key: string, ...answers: Answer[]) {
    this.answers.set(key, answers);
  }

  /** Signed out on a claimed instance (or an unclaimed one). */
  signedOut(claimed = true) {
    this.set("GET /v1/account/session", unauthorized);
    this.set("GET /v1/setup", {
      status: 200,
      body: { claimed, local_dev: false },
    });
  }

  /** A local dev instance (`orvano dev`, spec 0059): `GET /v1/setup` says `local_dev`. */
  localDev(claimed = true) {
    this.set("GET /v1/setup", {
      status: 200,
      body: { claimed, local_dev: true },
    });
  }

  sent(key: string) {
    return this.requests.filter((r) => `${r.method} ${r.path}` === key);
  }

  async install(page: Page) {
    await page.route("**/v1/**", (route) => this.answer(route));
  }

  private async answer(route: Route) {
    const request = route.request();
    const url = new URL(request.url());
    const key = `${request.method()} ${url.pathname}`;
    let body: unknown = undefined;
    try {
      body = request.postDataJSON();
    } catch {
      body = request.postData();
    }
    this.requests.push({
      method: request.method(),
      path: url.pathname,
      search: url.search,
      headers: request.headers(),
      body,
    });

    const instead = this.override?.({
      method: request.method(),
      path: url.pathname,
    });
    if (instead === "hold") {
      return;
    }
    const queue =
      this.answers.get(`${key}${url.search}`) ?? this.answers.get(key);
    if (!queue && !instead) {
      this.unanswered.push(key);
    }
    const answer =
      instead ??
      (queue
        ? queue.length > 1
          ? queue.shift()!
          : queue[0]
        : problem(404, "route.not_found", `No mock for ${key}.`));
    if (answer === "network") {
      await route.abort("connectionrefused");
      return;
    }

    await route.fulfill({
      status: answer.status,
      headers: { "Content-Type": "application/json", ...answer.headers },
      body: answer.body === undefined ? "" : JSON.stringify(answer.body),
    });
  }
}

/**
 * A clipboard of the page's own. Only Chromium can grant the real one, and tests that run side by side would share it.
 * A test that takes `navigator.clipboard` away with its own init script still wins: it runs after this one.
 */
function ownClipboard() {
  let held = "";
  Object.defineProperty(navigator, "clipboard", {
    configurable: true,
    value: {
      writeText: (text: string) => {
        held = text;
        return Promise.resolve();
      },
      readText: () => Promise.resolve(held),
    },
  });
}

export const test = base.extend<{ api: ApiMock }>({
  api: [
    async ({ page }, use) => {
      await page.addInitScript(ownClipboard);
      const api = new ApiMock();
      await api.install(page);
      await use(api);
    },
    { auto: true },
  ],
});
