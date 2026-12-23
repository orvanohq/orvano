import { readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

import type { Page } from "@playwright/test";

export const websiteRoot = path.resolve(
  path.dirname(fileURLToPath(import.meta.url)),
  "..",
);

interface Tokens {
  color: { tokens: { name: string; value: { light: string; dark: string } }[] };
  radius: { tokens: { name: string; value: string }[] };
}

const tokens = JSON.parse(
  readFileSync(
    path.join(websiteRoot, "../docs/design/design-system/tokens.json"),
    "utf8",
  ),
) as Tokens;

export type Theme = "light" | "dark";
export const themes: readonly Theme[] = ["light", "dark"];

export const pages = [
  ["the docs home", "/docs/"],
  ["Known gaps", "/docs/start/known-gaps/"],
  ["Feedback and problems", "/docs/start/feedback/"],
  ["Build your first app", "/docs/start/first-app/"],
  ["Settings", "/docs/operate/settings/"],
  ["Event list", "/docs/api/reference/events/"],
  ["Reading the API reference", "/docs/api/reference/"],
  ["Client API: rows", "/docs/api/reference/client/rows/"],
  ["Server API: users", "/docs/api/reference/server/users/"],
  ["Management API: sites", "/docs/api/reference/management/sites/"],
  ["Check your server", "/docs/start/check-your-server/"],
  ["Monitoring", "/docs/start/monitoring/"],
  ["Upgrades", "/docs/operate/upgrades/"],
  ["Versions and compatibility", "/docs/operate/compatibility/"],
  ["Security", "/docs/operate/security/"],
  ["Docs for agents", "/docs/start/docs-for-agents/"],
  ["The command palette", "/docs/start/command-palette/"],
  ["CLI quickstart", "/docs/cli/quickstart/"],
  ["Start a project", "/docs/cli/init/"],
  ["Config as code", "/docs/cli/config-as-code/"],
  ["Local dev stack", "/docs/cli/local-dev/"],
  ["Projects, keys and more", "/docs/cli/projects-and-keys/"],
  ["Storage from the CLI", "/docs/cli/storage/"],
  ["Logs from the CLI", "/docs/cli/logs/"],
  ["CLI reference", "/docs/cli/reference/"],
  ["Command list", "/docs/cli/commands/"],
  ["IDs", "/docs/concepts/ids/"],
  ["Project isolation", "/docs/concepts/project-isolation/"],
  ["Events", "/docs/concepts/events/"],
  ["Secrets encryption", "/docs/concepts/secrets-encryption/"],
  ["API overview", "/docs/api/overview/"],
  ["Errors", "/docs/api/errors/"],
  ["Pagination", "/docs/api/pagination/"],
  ["Safe retries", "/docs/api/idempotency/"],
  ["Dry runs", "/docs/api/dry-runs/"],
  ["Rate limits", "/docs/api/rate-limits/"],
  ["Contract", "/docs/api/contract/"],
  ["TypeScript SDK", "/docs/sdks/typescript/"],
  ["Next.js", "/docs/sdks/nextjs/"],
  ["Dart SDK", "/docs/sdks/dart/"],
  ["C# SDK", "/docs/sdks/csharp/"],
] as const;

/** A colour token as the browser reports it, `rgb(r, g, b)`. Reads tokens.json, never a typed value. */
export function colour(name: string, theme: Theme): string {
  const token = tokens.color.tokens.find((t) => t.name === name);
  if (!token) throw new Error(`tokens.json has no colour ${name}`);
  const hex = token.value[theme].replace("#", "");
  const [r, g, b] = [0, 2, 4].map((i) => parseInt(hex.slice(i, i + 2), 16));
  return `rgb(${r}, ${g}, ${b})`;
}

export function radius(name: string): string {
  const token = tokens.radius.tokens.find((t) => t.name === name);
  if (!token) throw new Error(`tokens.json has no radius ${name}`);
  return token.value;
}

/** Chooses a theme through Starlight's own storage key, before the page loads. */
export async function useTheme(page: Page, theme: Theme) {
  await page.addInitScript((value) => {
    localStorage.setItem("starlight-theme", value);
  }, theme);
}

/** Opens a page in a theme and waits until Starlight has applied it. */
export async function open(page: Page, url: string, theme: Theme) {
  await useTheme(page, theme);
  await page.goto(url);
  await page.waitForFunction(
    (value) => document.documentElement.dataset.theme === value,
    theme,
  );
}

/** Reads computed style properties of the first element matching a selector. */
export async function styles(page: Page, selector: string, props: string[]) {
  return page
    .locator(selector)
    .first()
    .evaluate((node, names) => {
      const style = getComputedStyle(node);
      return Object.fromEntries(
        names.map((name) => [name, style.getPropertyValue(name)]),
      );
    }, props);
}
