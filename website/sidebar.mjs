// @ts-check
// The docs sidebar: every group and its pages, in order (spec 0004). Starlight reads it for the navigation and
// llms.config.mjs for the llms.txt index and the per group sets (spec 0085), so a page goes here once. Groups follow what a
// reader wants to do, not the page's address (spec 0099): an address never changes, so /docs/start/mcp/ is an AI agents page.
import { readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { parse } from "yaml";

/** @typedef {{ label: string, collapsed?: boolean, items: Array<{ slug: string }> }} SidebarGroup */

const reference = "docs/api/reference";

/**
 * The API reference's pages, in the order of the page map the generator reads (spec 0099).
 * @type {string[]}
 */
const referencePages = parse(
  readFileSync(
    path.join(
      path.dirname(fileURLToPath(import.meta.url)),
      "api-reference.yaml",
    ),
    "utf8",
  ),
).pages.map((/** @type {{ path: string }} */ page) => page.path);

/**
 * One surface of the reference, folded until the reader opens it.
 * @param {string} label
 * @param {string} surface
 * @returns {SidebarGroup}
 */
const referenceGroup = (label, surface) => ({
  label,
  collapsed: true,
  items: referencePages
    .filter((page) => page.startsWith(`${surface}/`))
    .map((page) => ({ slug: `${reference}/${page}` })),
});

/** The generated pages of the API reference, the first page and the event list included. */
export const generatedReference = [
  reference,
  `${reference}/events`,
  ...referencePages.map((page) => `${reference}/${page}`),
];

/** @type {SidebarGroup[]} */
export const sidebar = [
  {
    label: "Start here",
    items: [
      { slug: "docs" },
      { slug: "docs/start/first-app" },
      { slug: "docs/start/install" },
      { slug: "docs/start/install-a-release" },
      { slug: "docs/start/coolify-and-dokploy" },
      { slug: "docs/start/first-run" },
      { slug: "docs/start/setup-check" },
      { slug: "docs/start/known-gaps" },
      { slug: "docs/start/feedback" },
    ],
  },
  {
    label: "Projects",
    items: [
      { slug: "docs/start/projects-and-platforms" },
      { slug: "docs/start/project-overview" },
      { slug: "docs/start/command-palette" },
      { slug: "docs/start/members-and-roles" },
      { slug: "docs/start/api-keys" },
      { slug: "docs/start/audit-log" },
      { slug: "docs/start/logs" },
    ],
  },
  {
    label: "Auth",
    items: [
      { slug: "docs/start/password-sign-in" },
      { slug: "docs/start/passwordless-sign-in" },
      { slug: "docs/start/google-and-apple-sign-in" },
      { slug: "docs/start/sessions" },
      { slug: "docs/start/users-and-labels" },
      { slug: "docs/start/abuse-protection" },
    ],
  },
  {
    label: "Database",
    items: [
      { slug: "docs/database/databases" },
      { slug: "docs/database/tables-and-migrations" },
      { slug: "docs/database/permissions" },
      { slug: "docs/database/rows" },
      { slug: "docs/database/typed-queries" },
      { slug: "docs/database/transactions" },
      { slug: "docs/database/sql-console" },
    ],
  },
  {
    label: "Storage",
    items: [
      { slug: "docs/storage/buckets-files" },
      { slug: "docs/storage/permissions" },
      { slug: "docs/storage/resumable-uploads" },
      { slug: "docs/storage/transforms" },
      { slug: "docs/storage/file-columns" },
      { slug: "docs/storage/s3" },
      { slug: "docs/storage/console" },
    ],
  },
  {
    label: "Realtime",
    items: [
      { slug: "docs/realtime" },
      { slug: "docs/realtime/typescript" },
      { slug: "docs/realtime/dart" },
      { slug: "docs/realtime/presence-broadcast" },
      { slug: "docs/realtime/room-rules" },
      { slug: "docs/realtime/resume" },
      { slug: "docs/realtime/console" },
    ],
  },
  {
    label: "Functions",
    items: [
      { slug: "docs/functions/runtimes-and-builds" },
      { slug: "docs/functions/deployments-and-secrets" },
      { slug: "docs/functions/github-deploys" },
      { slug: "docs/functions/calling-functions" },
      { slug: "docs/functions/triggers" },
      { slug: "docs/functions/console" },
    ],
  },
  {
    label: "Sites",
    items: [
      { slug: "docs/sites/static-sites" },
      { slug: "docs/sites/nextjs" },
      { slug: "docs/sites/custom-domains" },
      { slug: "docs/sites/github-deploys" },
      { slug: "docs/sites/console" },
    ],
  },
  {
    label: "Email",
    items: [
      { slug: "docs/start/email" },
      { slug: "docs/start/account-emails" },
      { slug: "docs/email/sending" },
      { slug: "docs/email/topics" },
      { slug: "docs/email/templates" },
      { slug: "docs/email/scheduling" },
    ],
  },
  {
    label: "Webhooks",
    items: [{ slug: "docs/webhooks" }],
  },
  {
    label: "AI agents",
    items: [
      { slug: "docs/start/mcp" },
      { slug: "docs/start/local-mcp" },
      { slug: "docs/start/mcp-oauth" },
      { slug: "docs/start/mcp-resources-prompts" },
      { slug: "docs/start/agent-tokens" },
      { slug: "docs/start/approvals" },
      { slug: "docs/start/skills" },
      { slug: "docs/start/docs-for-agents" },
      { slug: "docs/start/ai-console" },
    ],
  },
  {
    label: "CLI",
    items: [
      { slug: "docs/cli/quickstart" },
      { slug: "docs/cli/init" },
      { slug: "docs/cli/config-as-code" },
      { slug: "docs/cli/local-dev" },
      { slug: "docs/cli/projects-and-keys" },
      { slug: "docs/cli/storage" },
      { slug: "docs/cli/logs" },
      { slug: "docs/cli/reference" },
      { slug: "docs/cli/commands" },
    ],
  },
  {
    label: "SDKs",
    items: [
      { slug: "docs/sdks/typescript" },
      { slug: "docs/sdks/nextjs" },
      { slug: "docs/sdks/dart" },
      { slug: "docs/sdks/flutter" },
      { slug: "docs/sdks/csharp" },
    ],
  },
  {
    label: "Operate",
    items: [
      { slug: "docs/start/check-your-server" },
      { slug: "docs/start/monitoring" },
      { slug: "docs/operate/settings" },
      { slug: "docs/operate/console-address" },
      { slug: "docs/operate/backups" },
      { slug: "docs/operate/upgrades" },
      { slug: "docs/operate/compatibility" },
      { slug: "docs/start/function-sandbox" },
      { slug: "docs/operate/verify-a-release" },
      { slug: "docs/operate/security" },
    ],
  },
  {
    label: "Concepts",
    items: [
      { slug: "docs/concepts/ids" },
      { slug: "docs/concepts/project-isolation" },
      { slug: "docs/concepts/events" },
      { slug: "docs/concepts/secrets-encryption" },
    ],
  },
  {
    label: "API",
    items: [
      { slug: "docs/api/overview" },
      { slug: "docs/api/errors" },
      { slug: "docs/api/pagination" },
      { slug: "docs/api/idempotency" },
      { slug: "docs/api/dry-runs" },
      { slug: "docs/api/rate-limits" },
      { slug: "docs/api/contract" },
      { slug: `${reference}/events` },
      { slug: reference },
    ],
  },
  referenceGroup("Client API", "client"),
  referenceGroup("Server API", "server"),
  referenceGroup("Management API", "management"),
];
