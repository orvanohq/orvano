/**
 * The landing page's repeated copy (spec 0100, "Page content"). Every sentence about a service must be true on
 * main today; the spec names the docs pages that back it, and tests/landing.spec.ts looks for the words there. No
 * commands here: those come from the docs through snippets.ts.
 */
import type { IconName } from "./icons";

export const tagline = "The AI native backend you host yourself";

export const title = `Orvano: ${tagline.replace(/^The/, "the")}`;

export const description =
  "Database, auth, storage, realtime, functions, sites, email and webhooks on one server you run, built for AI coding agents, with limits you set.";

export const socialCard = {
  path: "/social-card.png",
  width: 1200,
  height: 630,
  alt: `Orvano. ${tagline}.`,
};

export const github = "https://github.com/orvanohq/orvano";

export interface Service {
  name: string;
  icon: IconName;
  href: string;
  text: string;
}

export const services: Service[] = [
  {
    name: "Database",
    icon: "database",
    href: "/docs/database/tables-and-migrations/",
    text: "Postgres tables with row level security, and migrations you read before they run.",
  },
  {
    name: "Auth",
    icon: "key-round",
    href: "/docs/start/password-sign-in/",
    text: "Email and password, magic links, six digit codes, and Google and Apple sign in.",
  },
  {
    name: "Storage",
    icon: "folder",
    href: "/docs/storage/buckets-files/",
    text: "Buckets with their own rules, resumable uploads, signed links and resized images.",
  },
  {
    name: "Realtime",
    icon: "radio",
    href: "/docs/realtime/",
    text: "Row and file events, checked against the same read rules as the API, plus presence and broadcast.",
  },
  {
    name: "Functions",
    icon: "square-function",
    href: "/docs/functions/calling-functions/",
    text: "Node.js, Dart and .NET code in a sandbox, run by a request, an event or a schedule.",
  },
  {
    name: "Sites",
    icon: "globe",
    href: "/docs/sites/static-sites/",
    text: "Static sites and Next.js apps, with preview addresses, rollback and your own domains.",
  },
  {
    name: "Email",
    icon: "mail",
    href: "/docs/email/sending/",
    text: "Templates, topics and scheduled sends to your users, through your own SMTP server.",
  },
  {
    name: "Webhooks",
    icon: "webhook",
    href: "/docs/webhooks/",
    text: "Signed events to your own endpoints, with retries, a delivery log and replay.",
  },
];

export interface SessionStep {
  /** An MCP tool, as /docs/start/mcp/ names it. */
  tool: string;
  did: string;
  /** The table or column it acts on, set in mono. */
  object?: string;
  outcome: string;
  tone: "done" | "planned" | "waiting";
}

export const session: SessionStep[] = [
  {
    tool: "describe_schema",
    did: "Read the tables and their rules",
    outcome: "Done",
    tone: "done",
  },
  {
    tool: "plan_migration",
    did: "Add table",
    object: "ingredients",
    outcome: "Planned",
    tone: "planned",
  },
  {
    tool: "apply_migration",
    did: "Add table",
    object: "ingredients",
    outcome: "Applied",
    tone: "done",
  },
  {
    tool: "generate_types",
    did: "TypeScript types for the new table",
    outcome: "Done",
    tone: "done",
  },
  {
    tool: "plan_migration",
    did: "Drop column",
    object: "recipes.legacy_slug",
    outcome: "Planned",
    tone: "planned",
  },
  {
    tool: "apply_migration",
    did: "Drop column",
    object: "recipes.legacy_slug",
    outcome: "Waits for you",
    tone: "waiting",
  },
];

/** What the server needs, in the words of /docs/start/install/; tests/landing.spec.ts compares every row (AC-7). */
export const needs: Array<{ name: string; text: string }> = [
  { name: "Server", text: "2 vCPUs, 4 GB of memory and 10 GB of free disk" },
  { name: "System", text: "Ubuntu 24.04 or Debian 12" },
  { name: "Ports", text: "80 and 443, open to the internet" },
  { name: "Address", text: "A domain, or localhost to try it out" },
];
