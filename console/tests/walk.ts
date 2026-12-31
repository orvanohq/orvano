import { readFileSync } from "node:fs";

import type {
  AgentActivity,
  AgentAuthorizationRequest,
  AgentToken,
  ApiKey,
  Approval,
  AuditEvent,
  Backup,
  DbBackup,
  EmailMessage,
  EmailSend,
  EmailTopic,
  GitHubAppStatus,
  GitHubInstallation,
  Platform,
  RoomRule,
  SigningKey,
  WebhookMessage,
} from "@orvano/management";

import type { PageKey } from "../src/router/pages";
import {
  adminMember,
  type ApiMock,
  appliedMigration,
  databaseInfo,
  noGitHubApp,
  page as listPage,
  sampleProject,
  sampleUser,
  signedIn,
} from "./fixtures";
import {
  build,
  deployment,
  functionPath,
  githubLink,
  run,
  trigger,
} from "./functions";
import { path, projectPath } from "./helpers";
import { answerLogs, logEntry, logsPath } from "./logs";
import { answerResources, orders, shipped } from "./palette";
import { recipe, rowsSchema, listKey as rowsKey } from "./rows";
import { alias, domain, siteLink, sitePath } from "./sites";
import {
  answerBucket,
  bucket,
  fileEntry,
  storagePath,
  storedFile,
} from "./storage";

/**
 * Every console page once, for the walk of `completeness.spec.ts` (spec 0098): the address that shows it with
 * something on it, what it shows, and what each role finds there. Keyed by `PageKey`, so a page added to `pages.ts` fails the type
 * check until it is listed here.
 */

const day = "2026-12-10T12:00:00.000000Z";
const ok = (body: unknown) => ({ status: 200, body });

const platform: Platform = {
  id: "plt_01jf8k2m4q0000000000000000",
  project_id: sampleProject.id,
  type: "web",
  name: "Web app",
  identifier: "https://app.example.com",
  created_at: day,
  updated_at: day,
};

const apiKey: ApiKey = {
  id: "key_01jf8k2m4q0000000000000000",
  project_id: sampleProject.id,
  name: "Backend",
  scopes: ["auth.read", "database.read"],
  secret_hint: "cdef",
  status: "live",
  expires_at: null,
  revoked_at: null,
  last_used_at: null,
  rolled_to_id: null,
  created_at: day,
  updated_at: day,
};

const agentToken: AgentToken = {
  id: "agt_01jf8k2m4q0000000000000000",
  project_id: sampleProject.id,
  name: "Claude Code",
  scopes: ["database.read"],
  dry_run_only: false,
  secret_hint: "cdef",
  status: "live",
  issued_by: { id: signedIn.account.id, name: "Ada Lovelace" },
  expires_at: "2027-12-30T18:00:00.000000Z",
  revoked_at: null,
  revoked_reason: null,
  last_used_at: null,
  created_at: day,
  updated_at: day,
  oauth_client: null,
};

const signingKey: SigningKey = {
  id: "sgk_01jf8k2m4q0000000000000002",
  algorithm: "ES256",
  status: "current",
  public_jwk: {
    kty: "EC",
    crv: "P-256",
    x: "f83OJ3D2xF1Bg8vub9tLe1gHMzV76e8Tus9uPHvRVEU",
    y: "x_FEzRu9m36HLN_tue659LNpXW6pCyStikYjKIWI5a0",
    kid: "sgk_01jf8k2m4q0000000000000002",
    alg: "ES256",
    use: "sig",
  },
  created_at: day,
  retires_at: null,
};

const retiringKey: SigningKey = {
  ...signingKey,
  id: "sgk_01jf8k2m4q0000000000000001",
  status: "retiring",
  retires_at: "2026-12-10T12:20:00.000000Z",
};

const auditEvent: AuditEvent = {
  id: "aud_01jf8k2m4q0000000000000001",
  occurred_at: day,
  actor: { type: "account", id: signedIn.account.id, name: "ada@example.com" },
  action: "project.renamed",
  target: { type: "project", id: sampleProject.id },
  organization_id: "org_01jf8k2m4q0000000000000000",
  project_id: sampleProject.id,
  diff: { before: { name: "Store" }, after: { name: "Shop" } },
  ip: "203.0.113.7",
  request_id: "req_01jf8k2m4q0000000000000000",
  mcp_tool: null,
};

const activity: AgentActivity = {
  id: "aud_01jf8k2m4q0000000000000002",
  occurred_at: day,
  agent: { id: agentToken.id, name: "Claude Code" },
  mcp_tool: "create_bucket",
  action: "bucket.created",
  target: { type: "bucket", id: "bkt_01jf8k2m4q0000000000000000" },
  diff: { before: null, after: { name: "photos", public: false } },
  request_id: "req_01jf8k2m4q0000000000000000",
};

const approval = {
  id: "apr_01jf8k2m4q0000000000000001",
  project_id: sampleProject.id,
  kind: "migration",
  target_id: "mig_01jf8k2m4q0000000000000001",
  status: "pending",
  title: "Drop column legacy_slug from recipes",
  reason: "Slugs are generated IDs now, so the old column is unused.",
  preview: {
    lines: ['ALTER TABLE "recipes" DROP COLUMN "legacy_slug";'],
    destructive: true,
    changes_rules: false,
    affects: ["recipes.legacy_slug"],
    warnings: [],
  },
  agent: { id: agentToken.id, name: "Claude Code", status: "live" },
  issued_by: { id: signedIn.account.id, name: "Alex Kim", email: "a@acme.dev" },
  via: "mcp",
  created_at: day,
  expires_at: "2027-12-10T12:00:00.000000Z",
  decided_at: null,
  decided_by: null,
  note: null,
  void_reason: null,
} as Approval;

const topic: EmailTopic = {
  id: "tpc_01jf8k2m4q0000000000000001",
  key: "news",
  name: "Product news",
  description: "What we shipped this month.",
  self_service: true,
  subscriber_count: 3,
  created_at: day,
  updated_at: day,
};

const send: EmailSend = {
  id: "snd_01jf8k2m4q0000000000000001",
  topic: "news",
  user_ids: null,
  template: null,
  subject: "December news",
  status: "scheduled",
  error: null,
  recipients: { estimated: 3, queued: 0, sent: 0, failed: 0, skipped: 0 },
  send_at: "2027-12-10T12:00:00.000000Z",
  canceled_at: null,
  created_at: day,
  updated_at: day,
};

const message = {
  id: "eml_01jf8k2m4q0000000000000001",
  send_id: null,
  kind: "magic_link",
  to: "ada@users.example.com",
  user_id: null,
  status: "sent",
  attempts: 1,
  error: null,
  created_at: day,
  updated_at: day,
  sent_at: day,
} as EmailMessage;

const roomRule: RoomRule = {
  prefix: "chat",
  join: ["users"],
  send: ["label:staff"],
  created_at: day,
  updated_at: day,
};

const delivery: WebhookMessage = {
  id: "msg_01jf8k2m4q0000000000000010",
  webhook_id: orders.id,
  event_id: "evt_01jf8k2m4q0000000000000010",
  event_type: "db.row.created",
  test: false,
  status: "failed",
  attempt_count: 8,
  next_attempt_at: null,
  response_status: 500,
  error: "http_status",
  duration_ms: 120,
  created_at: day,
  completed_at: day,
};

const dbBackup: DbBackup = {
  id: "bkp_01jf8k2m4q00000000000000p1",
  kind: "project",
  status: "succeeded",
  target: "local",
  created_at: day,
  started_at: day,
  finished_at: day,
  expires_at: "2027-12-22T09:00:30Z",
  total_bytes: 1048576,
  database_bytes: 1048576,
  files_bytes: null,
  orvano_version: "0.3.0",
  failure_reason: null,
  requested_by: { type: "account", id: signedIn.account.id },
  schema_matches: true,
  restorable: true,
};

const gitHubApp: GitHubAppStatus = {
  ...noGitHubApp,
  app: {
    app_id: 42,
    slug: "orvano-acme",
    name: "Orvano acme",
    owner: "acme",
    owner_type: "organization",
    html_url: "https://github.com/apps/orvano-acme",
    install_url: "https://github.com/apps/orvano-acme/installations/new",
    settings_url:
      "https://github.com/organizations/acme/settings/apps/orvano-acme",
    created_at: day,
  },
};

const installation: GitHubInstallation = {
  id: 1001,
  account: "acme",
  account_type: "organization",
  repository_selection: "selected",
  html_url: "https://github.com/organizations/acme/settings/installations/1001",
  pull_request_comments: true,
};

const authorization: AgentAuthorizationRequest = {
  client: {
    id: "oac_01jf8k2m4q0000000000000000",
    client_id: "orvano_client_0123456789abcdef",
    name: "Claude Code",
    kind: "registered",
  },
  client_host: null,
  client_created_at: day,
  redirect_uri: "https://app.example.test/oauth/callback",
  redirect_origin: "https://app.example.test",
  redirect_loopback: false,
  requested_scopes: ["database.read"],
  suggested_name: "Claude Code",
  resource: "https://orvano.test/mcp",
  client_ip: "198.51.100.7",
  approver_ip: "203.0.113.9",
  created_at: day,
  expires_at: "2027-12-10T12:00:00.000000Z",
  status: "pending",
  request_tag: "dGFnLW9mLXRoZS1yZXF1ZXN0LXNob3duLW9uLXRoZS1wYWdl",
};

/** One of everything, so every list, row action and form of the console has something to show. */
export function answerFull(api: ApiMock) {
  answerResources(api);
  answerLogs(api, [logEntry()]);
  api.set("GET /v1/db/default/schema", ok(rowsSchema));
  api.set(rowsKey("recipes"), ok(listPage([recipe(1), recipe(2)])));
  api.set("GET /v1/db/default/tables/recipes/rows/count", ok({ count: 2 }));
  api.set("GET /v1/db/default/migrations", ok(listPage([appliedMigration()])));
  api.set(
    "GET /v1/db/databases",
    ok(listPage([databaseInfo("default"), databaseInfo("analytics")])),
  );
  api.set("GET /v1/db/backups", ok(listPage([dbBackup])));
  api.set("GET /v1/backups", ok(listPage([dbBackup as unknown as Backup])));
  answerBucket(api, bucket("photos"), [fileEntry(storedFile("cat.png"))]);
  api.set("GET /v1/platforms", ok(listPage([platform])));
  api.set("GET /v1/api_keys", ok(listPage([apiKey])));
  api.set("GET /v1/agent_tokens", ok(listPage([agentToken])));
  api.set("GET /v1/signing_keys", ok(listPage([signingKey, retiringKey])));
  api.set("GET /v1/audit_events", ok(listPage([auditEvent])));
  api.set("GET /v1/agent_activity", ok(listPage([activity])));
  api.set("GET /v1/approvals", ok(listPage([approval])));
  api.set("GET /v1/approvals/count", ok({ pending: 1 }));
  api.set("GET /v1/invitations", ok(listPage([])));
  api.set("GET /v1/auth/users", ok(listPage([sampleUser])));
  api.set("GET /v1/email/topics", ok(listPage([topic])));
  api.set("GET /v1/email/sends", ok(listPage([send])));
  api.set("GET /v1/email/messages", ok(listPage([message])));
  api.set("GET /v1/realtime/room_rules", ok(listPage([roomRule])));
  api.set(`GET /v1/webhooks/${orders.id}/messages`, ok(listPage([delivery])));
  api.set(
    "GET /v1/secrets",
    ok(
      listPage([
        {
          name: "STRIPE_KEY",
          created_at: day,
          updated_at: day,
        },
      ]),
    ),
  );
  api.set("GET /v1/functions/hello/builds", ok(listPage([build()])));
  api.set("GET /v1/functions/hello/deployments", ok(listPage([deployment()])));
  api.set("GET /v1/functions/hello/runs", ok(listPage([run()])));
  api.set("GET /v1/functions/hello/triggers", ok({ data: [trigger()] }));
  api.set("GET /v1/functions/hello/github", ok(githubLink()));
  api.set("GET /v1/sites/web/aliases", ok(listPage([alias()])));
  api.set("GET /v1/sites/web/github", ok(siteLink()));
  api.set("GET /v1/domains", ok(listPage([domain()])));
  api.set("GET /v1/github/app", ok(gitHubApp));
  api.set("GET /v1/github/installations", ok(listPage([installation])));
  api.set(
    "GET /v1/members",
    ok(
      listPage([
        adminMember,
        {
          ...adminMember,
          id: "mem_01jf8k2m4q0000000000000001",
          account_id: "acc_01jf8k2m4q0000000000000001",
          email: "grace@example.com",
          name: "Grace Hopper",
          role: "viewer",
        },
      ]),
    ),
  );
}

/** The roles a signed in person has, the lowest last. */
export const roles = ["admin", "developer", "viewer"] as const;
export type WalkRole = (typeof roles)[number];

/** One page of the walk (spec 0098, *Page walk*). */
export type Visit = {
  /** The address that shows the page with data. */
  url: string;
  /** Text from the mocked data (or, for a page with none, of the page) that shows to every role that may read it. */
  shows: string | RegExp;
  /** Which note a role gets that may read the page but not change it. */
  note?: { [role in WalkRole]?: string };
  /** The "Only admins can…" title every other role gets in the page's place. */
  adminsOnly?: string;
  /** Buttons and fields a viewer may still use, by their accessible name, past `everyone` in the spec. */
  keeps?: readonly RegExp[];
  /** Roles sent to another page. */
  redirects?: { [role in WalkRole]?: PageKey };
  /** `false` for a page that reads nothing of its own: nothing to load or to fail. */
  reads?: false;
  /** Opens signed out: the visitor has no role. */
  guest?: true;
  /** The page's own answers, on top of `answerFull`. */
  answers?: (api: ApiMock) => void;
  /** Reads (`GET` paths) whose failure the page keeps to itself, each with the reason. */
  quiet?: Record<string, string>;
  /** The page itself needs the server's address (`/v1/mcp_setup`), so it says when that read fails. */
  saysAddress?: true;
  /** The address of one that does not exist, with the read that says so. */
  missing?: {
    url: string;
    read?: readonly [key: string, code: string];
    says: RegExp;
  };
};

const project = (route: string) => projectPath(route);
const table = "&table=recipes";

const canChange = (text: string) => ({ viewer: text });
const schemaNote = canChange(
  "You have read access. Developers and admins change the schema.",
);
const settingsNote = canChange(
  "You can read these settings. Developers and admins can change them.",
);

const noTable = (route: string) => ({
  url: `${project(route)}&table=nope`,
  says: /nope/,
});
const noFunction = (tab = "") => ({
  url: functionPath(tab, "nope"),
  read: ["GET /v1/functions/nope", "function.not_found"] as const,
  says: /not found/i,
});
const noSite = (tab = "") => ({
  url: sitePath(tab, "nope"),
  read: ["GET /v1/sites/nope", "site.not_found"] as const,
  says: /not found/i,
});
const noBucket = (tab: Parameters<typeof storagePath>[0] = "") => ({
  url: storagePath(tab, "&bucket=nope"),
  read: ["GET /v1/storage/buckets/nope", "storage.bucket_not_found"] as const,
  says: /not found/i,
});

const databaseKeeps = [/^Database/];
const noCounts = {
  "/v1/db/default/schema/stats": "the row counts stay away",
  "/v1/db/databases": "the database menu says it",
};
const runtimeNames = {
  "/v1/function_runtimes": "the runtime's ID shows in place of its name",
};

export const visits: Record<PageKey, Visit> = {
  projects: {
    url: path("/"),
    shows: sampleProject.name,
    quiet: {
      "/v1/setup/checks": "only a notice when a check fails",
      "/v1/updates/status": "only a notice when a release is out",
      "/v1/usage/projects": "the row says Usage unavailable",
    },
  },
  members: {
    url: path("/members/"),
    shows: "grace@example.com",
    note: {
      developer:
        "You can see who has access. Admins invite people, change roles and remove members.",
      viewer:
        "You can see who has access. Admins invite people, change roles and remove members.",
    },
    quiet: { "/v1/email/smtp": "the invite dialog offers the link alone" },
  },
  auditLog: {
    url: path("/audit-log/"),
    shows: "project.renamed",
    adminsOnly: "Only admins can read the audit log.",
    quiet: { "/v1/projects": "the project filter shows IDs" },
  },
  instanceSettings: {
    url: path("/settings/"),
    shows: "/opt/orvano/backups",
    adminsOnly: "Only admins can change instance settings.",
  },
  setupCheck: {
    url: path("/setup-check/"),
    shows: "Let's Encrypt certificate",
    adminsOnly: "Only admins can run the setup check.",
    quiet: { "/v1/projects": "only picks what the last button says" },
  },
  kit: {
    url: path("/kit/"),
    shows: "Base components",
    reads: false,
    keeps: [/./],
  },
  overview: {
    url: project("/project/overview/"),
    saysAddress: true,
    shows: "Healthy",
    keeps: [/^Last /],
    quiet: {
      "/v1/platforms":
        "only the step that adds the first platform waits for it",
    },
  },
  authUsers: {
    url: project("/project/auth/"),
    shows: sampleUser.email!,
    keeps: [/^Search$/, /^Label$/, /^Status$/],
  },
  authSignInMethods: {
    url: project("/project/auth/sign-in-methods/"),
    shows: "Magic link",
    note: settingsNote,
  },
  authEmails: {
    url: project("/project/auth/emails/"),
    shows: "ada@users.example.com",
    note: canChange(
      "You have read access. Developers and admins change the emails and send tests.",
    ),
  },
  authSecurity: {
    url: project("/project/auth/security/"),
    shows: "Limits",
    note: settingsNote,
  },
  authUser: {
    url: `${project("/project/auth/user/")}&user=${sampleUser.id}`,
    shows: sampleUser.id,
    note: canChange(
      "You can read this user. Developers and admins can change them.",
    ),
    missing: {
      url: `${project("/project/auth/user/")}&user=usr_01jf8k2m4q0000000000000099`,
      read: [
        "GET /v1/auth/users/usr_01jf8k2m4q0000000000000099",
        "user.not_found",
      ],
      says: /not found/i,
    },
  },
  databases: {
    url: project("/project/databases/"),
    shows: "analytics",
    note: canChange(
      "You have read access. Developers and admins create and delete databases.",
    ),
    keeps: [/^Backups$/],
  },
  database: {
    url: project("/project/database/") + table,
    shows: "Recipe 1",
    note: canChange(
      "You have read access. Developers and admins change rows and the schema.",
    ),
    keeps: [
      ...databaseKeeps,
      /^Filter$/,
      /^Sort/,
      /^Open row/,
      /^Rows per page$/,
      /^Previous$/,
      /^Next$/,
    ],
    missing: noTable("/project/database/"),
    quiet: {
      ...noCounts,
      "/v1/db/default/tables/recipes/rows/count": "the total stays away",
    },
  },
  databaseSchema: {
    url: project("/project/database/schema/") + table,
    shows: "author_id",
    note: schemaNote,
    keeps: databaseKeeps,
    missing: noTable("/project/database/schema/"),
    quiet: noCounts,
  },
  databasePermissions: {
    url: project("/project/database/permissions/") + table,
    shows: "No app user or visitor can reach this table yet.",
    note: schemaNote,
    keeps: databaseKeeps,
    missing: noTable("/project/database/permissions/"),
    quiet: noCounts,
  },
  databaseIndexes: {
    url: project("/project/database/indexes/") + table,
    shows: "recipes_pkey",
    note: schemaNote,
    keeps: databaseKeeps,
    missing: noTable("/project/database/indexes/"),
    quiet: noCounts,
  },
  databaseMigrations: {
    url: project("/project/database/migrations/"),
    shows: "Add column posts.subtitle",
    note: schemaNote,
    keeps: databaseKeeps,
    quiet: noCounts,
  },
  databaseSql: {
    url: project("/project/database/sql/"),
    shows: "SQL console",
    note: canChange("Only developers and admins can run SQL in the console."),
    keeps: databaseKeeps,
    quiet: noCounts,
  },
  databaseBackups: {
    url: project("/project/databases/backups/"),
    shows: "project",
    note: canChange(
      "You have read access. Developers and admins back up this project's rows, and only admins restore them.",
    ),
  },
  storage: {
    url: storagePath("", "&bucket=photos"),
    shows: "cat.png",
    note: canChange(
      "You have read access. Developers and admins upload, change and delete files.",
    ),
    keeps: [/^Filter by name start$/, /^List$/, /^Grid$/, /^Actions for/],
    missing: noBucket(),
  },
  storageRules: {
    url: storagePath("rules/", "&bucket=photos"),
    shows: "No app user or visitor can reach this bucket's files yet.",
    note: canChange(
      "You have read access. Developers and admins change a bucket's rules.",
    ),
    missing: noBucket("rules/"),
  },
  storageSettings: {
    url: storagePath("settings/", "&bucket=photos"),
    shows: "photos",
    note: canChange(
      "You have read access. Developers and admins change and delete buckets.",
    ),
    missing: noBucket("settings/"),
  },
  realtime: {
    url: project("/project/realtime/"),
    shows: "label:staff",
    note: canChange(
      "Live events need the developer role. Ask an admin if you need them.",
    ),
  },
  functions: {
    url: functionPath(),
    shows: "bld_01jf8k2m4q0000000000000001",
    note: canChange(
      "You can read deployments, builds and their logs. Developers and admins deploy, roll back and delete.",
    ),
    keeps: [/^Log of build/],
    quiet: runtimeNames,
    missing: noFunction(),
  },
  functionRuns: {
    url: functionPath("runs/"),
    shows: /Succeeded/,
    keeps: [/^Outcome$/],
    quiet: runtimeNames,
    missing: noFunction("runs/"),
  },
  functionLogs: {
    url: functionPath("logs/"),
    shows: "Following",
    keeps: [/^Level$/, /^Search/, /^Pause$/, /^Resume$/, /^Clear$/],
    quiet: {
      ...runtimeNames,
      "/v1/logs": "the log says Waiting and asks again",
    },
    missing: noFunction("logs/"),
  },
  functionTriggers: {
    url: functionPath("triggers/"),
    shows: /Event|Schedule/,
    note: canChange(
      "You can see this function's triggers. Developers and admins add, change and delete them.",
    ),
    quiet: {
      ...runtimeNames,
      "/v1/webhooks/event_types": "Add and Edit say it in their dialog",
    },
    missing: noFunction("triggers/"),
  },
  functionInvoke: {
    url: functionPath("invoke/"),
    shows: "hello",
    note: canChange(
      "Calling a function from the console needs the developer role.",
    ),
    quiet: runtimeNames,
    missing: noFunction("invoke/"),
  },
  functionGitHub: {
    url: functionPath("github/"),
    shows: "acme/functions",
    note: canChange(
      "You can see this function's GitHub link. Developers and admins link, deploy and remove it.",
    ),
    quiet: {
      ...runtimeNames,
      "/v1/github/installations": "the Change form says it",
    },
    missing: noFunction("github/"),
  },
  functionSettings: {
    url: functionPath("settings/"),
    shows: "Limits",
    note: canChange(
      "You can read this function's settings. Developers and admins change them.",
    ),
    missing: noFunction("settings/"),
  },
  functionSecrets: {
    url: project("/project/functions/secrets/"),
    shows: "STRIPE_KEY",
    note: canChange(
      "You can see the secret names. Developers and admins add, change and delete secrets.",
    ),
    quiet: runtimeNames,
  },
  sites: {
    url: sitePath(),
    shows: "dp_01jf8k2m",
    note: canChange(
      "You can read deployments and their build logs. Developers and admins deploy, promote and roll back.",
    ),
    missing: noSite(),
  },
  sitePreviews: {
    url: sitePath("previews/"),
    shows: "feature-login",
    missing: noSite("previews/"),
  },
  siteEnvironment: {
    url: sitePath("environment/"),
    shows: "Production",
    note: canChange(
      "You can read the environment. Developers and admins change it.",
    ),
    missing: noSite("environment/"),
  },
  siteGitHub: {
    url: sitePath("github/"),
    shows: "acme/web",
    note: canChange(
      "You can see this site's GitHub link. Developers and admins link, deploy and remove it.",
    ),
    missing: noSite("github/"),
    quiet: { "/v1/github/installations": "the Change form says it" },
  },
  siteSettings: {
    url: sitePath("settings/"),
    shows: "web",
    note: canChange(
      "You can read this site's settings. Developers and admins change and delete it.",
    ),
    missing: noSite("settings/"),
  },
  siteDomains: {
    url: project("/project/sites/domains/"),
    shows: "www.example.com",
    note: canChange(
      "You can read the domains and their records. Developers and admins add, verify, change and remove them.",
    ),
    keeps: [/^www\.example\.com$/],
  },
  webhooks: {
    url: project("/project/webhooks/"),
    shows: orders.url,
    note: canChange(
      "Developers and admins can add, change and delete webhooks.",
    ),
    quiet: {
      "/v1/webhooks/event_types": "Add and Edit say it in their dialog",
    },
    keeps: [/^Deliveries of/],
  },
  email: {
    url: project("/project/email/"),
    shows: "December news",
    note: canChange(
      "Viewers can read the sends below. Developers and admins can send email.",
    ),
    keeps: [/^View log of/],
    quiet: {
      "/v1/email/auth_templates": "a send says it when SMTP is missing",
      "/v1/email/topics": "shown once a topic is what the email goes to",
      "/v1/email/templates": "shown once the email uses a template",
    },
  },
  emailTemplates: {
    url: project("/project/email/templates/"),
    shows: shipped.key,
    note: canChange(
      "Developers and admins can create, change and delete templates.",
    ),
  },
  emailTopics: {
    url: project("/project/email/topics/"),
    shows: "Product news",
    note: canChange(
      "Developers and admins can create, change and delete topics.",
    ),
    keeps: [/^Subscribers of/],
  },
  emailLog: {
    url: project("/project/email/log/"),
    shows: "ada@users.example.com",
    keeps: [/^Status$/, /^Source$/, /^User$/],
  },
  emailSmtp: {
    url: project("/project/email/smtp/"),
    shows:
      "This project has no settings of its own, so the instance's settings send its email.",
  },
  emailTemplate: {
    url: `${project("/project/email/template/")}&key=${shipped.key}`,
    shows: shipped.key,
    note: canChange(
      "Viewers can read templates. Developers and admins can change, test and delete them.",
    ),
    keeps: [/^\{\{\w+\}\}$/],
    missing: {
      url: `${project("/project/email/template/")}&key=nope`,
      read: ["GET /v1/email/templates/nope", "email.template_not_found"],
      says: /no template/i,
    },
    quiet: {
      "/v1/email/auth_templates": "a test send says it when SMTP is missing",
    },
  },
  ai: {
    url: project("/project/ai/"),
    saysAddress: true,
    shows: "Claude Code",
    note: canChange(
      "You have read access. Developers and admins connect agents, issue tokens and revoke them.",
    ),
    keeps: [/^Show revoked/, /^Activity of/],
  },
  aiActivity: {
    url: project("/project/ai/activity/"),
    shows: "bucket.created",
    keeps: [/^Agent$/, /^Way in$/, /^Time range$/],
  },
  approvals: {
    url: project("/project/ai/approvals/"),
    shows: approval.title,
    note: canChange(
      "Developers and admins can approve or reject these changes.",
    ),
  },
  aiSetup: {
    url: project("/project/ai/setup/"),
    saysAddress: true,
    shows: "Setup",
    note: canChange(
      "Setting up an agent needs the developer role. Ask an admin if you need it.",
    ),
  },
  logs: {
    url: logsPath(),
    shows: "req_01jf8k2m4q0000000000000009",
    keeps: [
      /^Search/,
      /^Live$/,
      /^Time$/,
      /^Service$/,
      /^Level$/,
      /^Function$/,
      /^Order$/,
      /^Request ID$/,
      /^Show /,
    ],
    quiet: {
      "/v1/functions": "the Function filter says it, with its own Try again",
    },
  },
  settings: {
    url: project("/project/settings/"),
    shows: sampleProject.id,
    note: canChange(
      "You have read access. Developers and admins rename the project, and only admins delete it.",
    ),
    reads: false,
  },
  settingsPlatforms: {
    url: project("/project/settings/platforms/"),
    shows: "https://app.example.com",
    note: canChange(
      "You have read access. Developers and admins add, change and remove platforms.",
    ),
  },
  settingsApiKeys: {
    url: project("/project/settings/api-keys/"),
    shows: "Backend",
    note: canChange(
      "You have read access. Developers and admins create, roll and revoke API keys.",
    ),
    keeps: [/^Show revoked/],
  },
  settingsAgentTokens: {
    url: project("/project/settings/agent-tokens/"),
    shows: "Claude Code",
    redirects: { admin: "ai", developer: "ai", viewer: "ai" },
  },
  settingsSigningKeys: {
    url: project("/project/settings/signing-keys/"),
    shows: signingKey.id,
    note: canChange(
      "You have read access. Developers and admins rotate and revoke signing keys.",
    ),
  },
  settingsMembers: {
    url: project("/project/settings/members/"),
    shows: "grace@example.com",
  },
  settingsExport: {
    url: project("/project/settings/export/"),
    shows: "Export orvano.json",
    keeps: [/^Export orvano\.json$/],
    reads: false,
  },
  settingsDelete: {
    url: project("/project/settings/delete/"),
    shows: "Delete project",
    redirects: { developer: "settings", viewer: "settings" },
    reads: false,
  },
  setup: {
    url: path("/setup/"),
    shows: "Setup token",
    guest: true,
    reads: false,
    answers: (api) => api.signedOut(false),
  },
  signIn: {
    url: path("/sign-in/"),
    shows: "Password",
    guest: true,
    reads: false,
  },
  invite: {
    url: `${path("/invite/")}#${"a".repeat(43)}`,
    shows: "Acme",
    guest: true,
    answers: (api) =>
      api.set(
        "GET /v1/invitation",
        ok({
          email: "grace@example.com",
          role: "developer",
          organization: { name: "Acme" },
          invited_by_name: "Ada Lovelace",
          expires_at: "2027-12-08T10:00:00.000000Z",
        }),
      ),
  },
  forgotPassword: {
    url: path("/forgot-password/"),
    shows: "Send reset link",
    guest: true,
    reads: false,
  },
  resetPassword: {
    url: `${path("/reset-password/")}#orc_${"7".repeat(48)}`,
    shows: "New password",
    guest: true,
    reads: false,
  },
  device: {
    url: path("/device/"),
    shows: "Continue",
    reads: false,
    keeps: [/./],
  },
  authorize: {
    url: path("/authorize/"),
    shows: "Claude Code",
    keeps: [/^Not you/, /^Deny$/],
    answers: (api) => api.set("GET /v1/agent_authorization", ok(authorization)),
  },
  unsubscribe: {
    url: `${path("/unsubscribe/")}#token=${"A".repeat(107)}`,
    shows: "Product news",
    guest: true,
    answers: (api) =>
      api.set(
        "GET /v1/email/unsubscribe",
        ok({
          project_name: "recipes-prod",
          topic_name: "Product news",
          subscribed: true,
        }),
      ),
  },
};

type Operation = { operationId: string; "x-orvano-role"?: string };

const contract = JSON.parse(
  readFileSync(new URL("../../contract/openapi.json", import.meta.url), "utf8"),
) as { paths: Record<string, Record<string, Operation>> };

const templates = Object.entries(contract.paths).map(([template, methods]) => ({
  // A fixed segment wins over a parameter, as in the server's routing.
  fixed: template.split("/").filter((part) => !part.startsWith("{")).length,
  pattern: new RegExp(`^${template.replace(/\{[^}]+\}/g, "[^/]+")}$`),
  methods,
}));

/** The contract's operation for a request, with the lowest role that may call it (`x-orvano-role`). */
export function operationOf(method: string, pathname: string) {
  return templates
    .filter(
      (t) => t.pattern.test(pathname) && method.toLowerCase() in t.methods,
    )
    .sort((a, b) => b.fixed - a.fixed)[0]?.methods[method.toLowerCase()];
}

/** Answers everything the page `key` reads, for a person with `role` (or a guest page's signed out one). */
export function openAs(api: ApiMock, key: PageKey, role: WalkRole) {
  answerFull(api);
  if (visits[key].guest) {
    api.signedOut();
  } else {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role },
    });
    if (role !== "admin") {
      api.set("GET /v1/members", {
        status: 200,
        body: listPage([
          { ...adminMember, role },
          { ...adminMember, id: "mem_2", email: "grace@example.com" },
        ]),
      });
    }
  }
  visits[key].answers?.(api);
}
