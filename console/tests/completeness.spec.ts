import type { Page } from "@playwright/test";

import type { PageKey } from "../src/router/pages";
import { pages } from "../src/router/pages";
import { type Answer, expect, problem, test } from "./fixtures";
import { AxeBuilder } from "./axe";
import { hydrated } from "./helpers";
import { openAs, operationOf, roles, visits, type WalkRole } from "./walk";

/**
 * The page walk (spec 0098, AC-1, AC-8, AC-9, AC-10, AC-14, AC-16): every page of the console, for every role, with
 * its data, loading and failing. `walk.ts` lists the pages, and the type check fails until a new one is there.
 */

const keys = Object.keys(visits) as PageKey[];
/** The reads the console's frame makes on every page: they stay healthy while a page's own fail. */
const frame =
  /^\/v1\/(account\/session|setup|projects\/[^/]+|approvals\/count)$/;
/** The server's address in the top bar (spec 0105): its place stays empty when the read fails; `saysAddress` pages say why. */
const addressRead = "/v1/mcp_setup";
/** What a viewer may always use: it reads, copies, moves around or asks again. */
const everyone = [
  /^Copy/,
  /^Try again$/,
  /^Load more$/,
  /^Refresh$/,
  /^Details/,
  /^Sort by/,
];

const rolesOf = (key: PageKey): readonly WalkRole[] =>
  visits[key].guest ? ["admin"] : roles;

/** The roles that read the page itself, not a note in its place or another page. */
const readersOf = (key: PageKey) =>
  rolesOf(key).filter(
    (role) =>
      (!visits[key].adminsOnly || role === "admin") &&
      !visits[key].redirects?.[role],
  );

const alerts = (page: Page) =>
  page.getByRole("alert").filter({ hasText: /\S/ });

async function settled(page: Page) {
  await hydrated(page);
  // The kit draws every state, a busy one too.
  if (!page.url().includes("/kit/")) {
    await expect(page.locator("main [aria-busy=true]")).toHaveCount(0);
  }
}

async function axe(page: Page, what: string) {
  const { violations } = await new AxeBuilder({ page })
    .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
    .analyze();
  expect(
    violations.map((v) => [v.id, ...v.nodes.map((n) => String(n.target))]),
    what,
  ).toEqual([]);
}

/** The enabled buttons, links drawn as buttons and form controls of the page, by accessible name. */
const controls = (page: Page) =>
  page.evaluate(() => {
    const text = (e: Element | null | undefined) =>
      (e?.textContent ?? "").replace(/\s+/g, " ").trim();
    return [
      ...document.querySelectorAll<HTMLElement>(
        'main :is(button, input, select, textarea, [role="button"], a[data-slot="button"])',
      ),
    ]
      .filter(
        (e) =>
          !e.matches(
            ':disabled, [aria-disabled="true"], [readonly], [role="tab"]',
          ) &&
          // Radix keeps a hidden native select beside its own for forms.
          e.closest("[aria-hidden=true]") === null &&
          e.offsetParent !== null,
      )
      .map(
        (e) =>
          e.getAttribute("aria-label") ??
          (text(
            document.getElementById(e.getAttribute("aria-labelledby") ?? ""),
          ) ||
            text((e as HTMLInputElement).labels?.[0]) ||
            text(e)),
      );
  });

for (const key of keys) {
  const visit = visits[key];

  test(`${key} shows its data to each role, with nothing above the role`, async ({
    page,
    api,
  }) => {
    test.setTimeout(60_000);
    const errors: string[] = [];
    page.on("pageerror", (error) => errors.push(error.message));
    for (const role of rolesOf(key)) {
      openAs(api, key, role);
      api.requests.length = 0;
      await page.goto("about:blank");
      await page.goto(visit.url);
      await settled(page);
      const main = page.locator("main");

      await expect(page.getByRole("heading", { level: 1 }), role).toHaveCount(
        1,
      );
      const elsewhere = visit.redirects?.[role];
      if (elsewhere) {
        await expect(page, role).toHaveURL(
          new RegExp(`/console${pages[elsewhere].path}(\\?|$)`),
        );
      } else if (visit.adminsOnly && role !== "admin") {
        await expect(main, role).toContainText(visit.adminsOnly);
      } else {
        await expect(main, role).toContainText(visit.shows);
        const note = visit.note?.[role];
        const notes = page.getByRole("note");
        if (note) {
          await expect(notes.filter({ hasText: note }), role).toHaveCount(1);
        }
        if (role === "viewer") {
          const allowed = [...everyone, ...(visit.keeps ?? [])];
          expect(
            (await controls(page)).filter(
              (name) => !allowed.some((pattern) => pattern.test(name)),
            ),
            "a viewer finds no control that changes something",
          ).toEqual([]);
        }
      }
      if (key !== "kit") {
        await expect(alerts(page), role).toHaveCount(0);
      }
      expect(errors, role).toEqual([]);
      expect(api.unanswered, role).toEqual([]);

      const rank = (name: string) => roles.indexOf(name as WalkRole);
      expect(
        api.requests
          .filter((r) => {
            const least = operationOf(r.method, r.path)?.["x-orvano-role"];
            return least !== undefined && rank(role) > rank(least);
          })
          .map((r) => `${r.method} ${r.path}`),
        `requests above ${role}`,
      ).toEqual([]);
    }
  });

  if (visit.reads !== false && key !== "settingsAgentTokens") {
    test(`${key} says it is loading, and says why when its reads fail`, async ({
      page,
      api,
    }) => {
      openAs(api, key, "admin");
      const own = (path: string) => !frame.test(path);
      api.override = ({ method, path }) =>
        method === "GET" && own(path) ? "hold" : undefined;
      await page.goto(visit.url);
      await expect(
        page
          .getByRole("status")
          .filter({ hasText: /^(Loading|Reading|Checking|Counting)/ })
          .first(),
      ).toBeAttached();
      await expect(page.getByRole("heading", { level: 1 })).toHaveCount(1);

      await page.goto("about:blank");
      api.override = ({ method, path }) =>
        method === "GET" && own(path) ? outage("The page's data") : undefined;
      await page.goto(visit.url);
      await settled(page);
      await expect(page.getByRole("heading", { level: 1 })).toHaveCount(1);
      const alert = alerts(page).filter({ hasText: "did not answer" }).first();
      await expect(alert).toContainText("The page's data did not answer.");
      await expect(alert).toContainText("Try again in a minute.");
      await expect(
        page.getByRole("button", { name: "Try again" }).first(),
      ).toBeVisible();
      await axe(page, "failed");
    });

    test(`${key} shows each read that fails alone`, async ({
      page,
      api,
      browserName,
    }) => {
      test.skip(browserName !== "chromium", "the console's own logic");
      test.setTimeout(60_000);
      openAs(api, key, "admin");
      await page.goto(visit.url);
      await settled(page);
      const reads = [
        ...new Set(
          api.requests
            .filter((r) => r.method === "GET" && !frame.test(r.path))
            .map((r) => r.path),
        ),
      ];
      for (const read of reads) {
        api.override = ({ method, path }) =>
          method === "GET" && path === read ? outage(read) : undefined;
        await page.goto("about:blank");
        await page.goto(visit.url);
        await settled(page);
        const said = alerts(page).filter({
          hasText: `${read} did not answer.`,
        });
        const quiet =
          visit.quiet?.[read] ?? (read === addressRead && !visit.saysAddress);
        if (quiet) {
          await expect(said, `${read} is not quiet any more`).toHaveCount(0);
        } else {
          await expect(
            said.first(),
            `${read} failed without a word`,
          ).toBeVisible();
        }
      }
      expect(
        Object.keys(visit.quiet ?? {}).filter((read) => !reads.includes(read)),
        "quiet reads the page does not make",
      ).toEqual([]);
    });
  }

  if (visit.missing) {
    const { url, read, says } = visit.missing;
    test(`${key} says when there is no such one`, async ({
      page,
      api,
      browserName,
    }) => {
      test.skip(browserName !== "chromium", "the console's own logic");
      openAs(api, key, "admin");
      if (read) {
        api.set(read[0], problem(404, read[1], "No such one."));
      }
      await page.goto(url);
      await settled(page);
      await expect(page.getByRole("heading", { level: 1 })).toHaveCount(1);
      await expect(page.locator("main")).toContainText(says);
    });
  }

  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds no WCAG A or AA violations on ${key} in ${colorScheme}`, async ({
      page,
      api,
      browserName,
    }) => {
      test.skip(browserName !== "chromium", "axe runs on Chromium only");
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
      openAs(api, key, "admin");
      await page.goto(visit.url);
      await settled(page);
      await axe(page, colorScheme);
      const reader = readersOf(key).at(-1);
      if (reader === "viewer") {
        openAs(api, key, reader);
        await page.goto("about:blank");
        await page.goto(visit.url);
        await settled(page);
        await axe(page, `${colorScheme}, viewer`);
      }
    });
  }
}

/** A read that fails with words of its own, so the page's text says which one it was. */
function outage(what: string): Answer {
  return problem(503, "internal.unavailable", `${what} did not answer.`, {
    hint: "Try again in a minute.",
  });
}
