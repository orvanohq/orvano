import { AxeBuilder } from "./axe";
import type { Page } from "@playwright/test";
import type { AuditEvent, Project } from "@orvano/management";

import {
  expect,
  page as listPage,
  problem,
  sampleProject,
  signedIn,
  test,
  type ApiMock,
} from "./fixtures";
import { hydrated, path } from "./helpers";
import { actorTypeOfId, parseFilters } from "../src/audit-log/filters";

const list = "GET /v1/audit_events";

function event(n: number, extra: Partial<AuditEvent> = {}): AuditEvent {
  const id: AuditEvent["id"] = `aud_01jf8k2m4q00000000000000${String(n).padStart(2, "0")}`;
  return {
    id,
    occurred_at: `2026-12-01T10:${String(59 - n).padStart(2, "0")}:00.000000Z`,
    actor: {
      type: "account",
      id: signedIn.account.id,
      name: "ada@example.com",
    },
    action: "project.renamed",
    target: { type: "project", id: sampleProject.id },
    organization_id: "org_01jf8k2m4q0000000000000000",
    project_id: sampleProject.id,
    diff: { before: { name: "Store" }, after: { name: "Shop" } },
    ip: "203.0.113.7",
    request_id: "req_01jf8k2m4q0000000000000000",
    mcp_tool: null,
    ...extra,
  };
}

const deletedProject = "prj_01jf8k2m4q00000000000000zz";

const sample = [
  event(1),
  event(2, {
    action: "api_key.created",
    actor: {
      type: "api_key",
      id: "key_01jf8k2m4q0000000000000000",
      name: "Backend",
    },
    target: { type: "api_key", id: "key_01jf8k2m4q0000000000000001" },
    diff: {
      before: null,
      after: { name: "Backend", scopes: ["database.read"] },
    },
  }),
  event(3, {
    action: "account.sign_in_failed",
    actor: { type: "anonymous", id: null, name: null },
    target: { type: "account", id: null },
    project_id: null,
    diff: null,
    request_id: null,
  }),
  event(4, {
    action: "project.deleted",
    project_id: deletedProject,
    target: { type: "project", id: deletedProject },
    diff: { before: { name: "Old" }, after: null },
  }),
];

/** The query string of every list call, without `limit`. */
function listQueries(api: ApiMock) {
  return api.sent(list).map((r) => {
    const params = new URLSearchParams(r.search);
    params.delete("limit");
    return params.toString();
  });
}

async function open(page: Page, query = "") {
  await page.goto(path(`/audit-log/${query}`));
  await hydrated(page);
}

test.describe("audit log as an admin", () => {
  test("lists events newest first with the five columns", async ({
    page,
    api,
  }) => {
    api.set(list, { status: 200, body: listPage(sample) });
    await open(page);

    const table = page.getByRole("table", { name: /Audit events/ });
    await expect(table.getByRole("columnheader")).toHaveText([
      "Time",
      "Actor",
      "Action",
      "Target",
      "Project",
    ]);
    const rows = table.getByRole("row");
    await expect(rows).toHaveCount(5);
    await expect(rows.nth(1)).toContainText("project.renamed");
    await expect(rows.nth(1)).toContainText("Member");
    await expect(rows.nth(1)).toContainText(sampleProject.name);
    await expect(rows.nth(2)).toContainText("API key");
    await expect(rows.nth(2)).toContainText("Backend");
    await expect(rows.nth(3)).toContainText("Not signed in");
    await expect(rows.nth(3)).toContainText("Instance");
    await expect(rows.nth(4)).toContainText("(deleted)");
    await expect(page.getByText("Showing 4 events.")).toBeVisible();
    expect(new URLSearchParams(api.sent(list)[0].search).get("limit")).toBe(
      "50",
    );
  });

  test("Load more fetches the next page with the same query and the cursor", async ({
    page,
    api,
  }) => {
    api.set(
      list,
      { status: 200, body: listPage(sample.slice(0, 2), "cursor-1") },
      { status: 200, body: listPage(sample.slice(2)) },
    );
    await open(page, "?range=7d");
    await page.getByRole("button", { name: "Load more" }).click();
    await expect(page.getByText("Showing 4 events.")).toBeVisible();

    const [first, second] = api
      .sent(list)
      .map((r) => new URLSearchParams(r.search));
    expect(first.get("occurred_from")).toMatch(/Z$/);
    expect(second.get("occurred_from")).toBe(first.get("occurred_from"));
    expect(second.get("cursor")).toBe("cursor-1");
    expect(first.get("range")).toBeNull();
  });

  test("shows the empty, no match, loading and error states", async ({
    page,
    api,
  }) => {
    await open(page);
    await expect(
      page.getByRole("heading", { name: "No events yet." }),
    ).toBeVisible();

    await open(page, "?action=nothing.happened");
    await expect(
      page.getByRole("heading", { name: "No events match these filters." }),
    ).toBeVisible();
    await page
      .getByRole("main")
      .getByRole("button", { name: "Clear filters" })
      .last()
      .click();
    await expect(page).toHaveURL(/\/audit-log\/$/);
    // Clearing fetches the unfiltered list afresh; wait for its answer, or it can take the 500 queued below.
    await expect(
      page.getByRole("heading", { name: "No events yet." }),
    ).toBeVisible();

    api.set(list, problem(500, "internal.error", "Something broke."), {
      status: 200,
      body: listPage(sample),
    });
    await open(page);
    await expect(page.getByRole("main").getByRole("alert")).toContainText(
      "Something broke.",
    );
    await page.getByRole("button", { name: "Try again" }).click();
    await expect(
      page.getByRole("table", { name: /Audit events/ }),
    ).toBeVisible();
  });

  test("each filter goes into the address and the call, and a reload keeps them", async ({
    page,
    api,
  }) => {
    await open(page);

    await page.getByLabel("Action").fill("api_key.*");
    await page.getByLabel("Action").press("Enter");
    await expect(page).toHaveURL(/action=api_key\.\*/);

    await page.getByRole("combobox", { name: "Actor type" }).click();
    await page.getByRole("option", { name: "API key" }).click();
    await expect(page).toHaveURL(/actor_type=api_key/);

    await page.getByRole("combobox", { name: "Project" }).click();
    await page.getByRole("option", { name: sampleProject.name }).click();
    await expect(page).toHaveURL(new RegExp(`project_id=${sampleProject.id}`));

    await page.getByRole("button", { name: "More filters" }).click();
    await page.getByLabel("Target type").fill("api_key");
    await page.getByLabel("Target type").press("Tab");
    await page.getByLabel("Request ID").fill("req_01jf8k2m4q0000000000000000");
    await page.getByLabel("Request ID").press("Enter");
    await page.keyboard.press("Escape");
    await expect(
      page.getByRole("button", { name: "More filters 2 set" }),
    ).toBeVisible();

    await expect
      .poll(() => listQueries(api).at(-1))
      .toBe(
        `project_id=${sampleProject.id}&actor_type=api_key&action=api_key.*&target_type=api_key&request_id=req_01jf8k2m4q0000000000000000`,
      );

    const before = api.sent(list).length;
    await page.reload();
    await hydrated(page);
    await expect(page.getByLabel("Action")).toHaveValue("api_key.*");
    await expect.poll(() => api.sent(list).length).toBeGreaterThan(before);
    expect(listQueries(api).at(-1)).toContain(
      "request_id=req_01jf8k2m4q0000000000000000",
    );
  });

  test("a function's ID is a good actor ID, of the function kind only", () => {
    const id = "fnc_01jf8k2m4q0000000000000000";
    const errorsOf = (query: string) =>
      parseFilters(new URLSearchParams(query)).errors;

    expect(actorTypeOfId(id)).toBe("function");
    expect(errorsOf(`actor_id=${id}`)).toEqual({});
    expect(errorsOf(`actor_type=function&actor_id=${id}`)).toEqual({});
    expect(errorsOf(`actor_type=agent&actor_id=${id}`)).toEqual({
      actor_id: "This ID belongs to another kind of actor.",
    });
    expect(errorsOf("actor_id=run_01jf8k2m4q0000000000000000")).toEqual({
      actor_id:
        "Use an account, user, API key, agent or function ID (acc_, usr_, key_, agt_ or fnc_).",
    });
  });

  test("a function's changes show its name and filter by type and by ID", async ({
    page,
    api,
  }) => {
    const id = "fnc_01jf8k2m4q0000000000000000";
    api.set(list, {
      status: 200,
      body: listPage([
        event(1, {
          action: "user.updated",
          actor: { type: "function", id, name: "welcome" },
        }),
      ]),
    });
    await open(page);
    await expect(
      page.getByRole("row").filter({ hasText: "user.updated" }),
    ).toContainText("Functionwelcome");

    await page.getByRole("combobox", { name: "Actor type" }).click();
    await page.getByRole("option", { name: "Function" }).click();
    await expect
      .poll(() => listQueries(api).at(-1))
      .toBe("actor_type=function");

    await page.getByRole("link", { name: "user.updated" }).click();
    await page.getByRole("button", { name: "Filter by this actor" }).click();
    await expect.poll(() => listQueries(api).at(-1)).toBe(`actor_id=${id}`);
  });

  test("a custom range is sent as UTC with Z", async ({ page, api }) => {
    await open(page);
    await page.getByRole("combobox", { name: "Time" }).click();
    await page.getByRole("option", { name: "Custom" }).click();
    await page.getByLabel("From").fill("2026-12-01T09:30:00");
    await page.getByLabel("From").press("Enter");
    await expect(page).toHaveURL(
      /occurred_from=2026-12-0\dT\d\d%3A30%3A00\.000Z/,
    );
    await expect
      .poll(() =>
        new URLSearchParams(api.sent(list).at(-1)?.search).get("occurred_from"),
      )
      .toMatch(/^2026-12-0\dT\d\d:30:00\.000Z$/);
  });

  test("a bad filter shows its message and sends nothing until it is fixed", async ({
    page,
    api,
  }) => {
    await open(page, "?action=Bad!");
    await expect(page.getByText(/Use one action/)).toBeVisible();
    await expect(page.getByLabel("Action")).toHaveAttribute(
      "aria-invalid",
      "true",
    );
    expect(api.sent(list)).toHaveLength(0);

    await page.getByLabel("Action").fill("project.created");
    await page.getByLabel("Action").press("Enter");
    await expect
      .poll(() => listQueries(api))
      .toEqual(["action=project.created"]);
  });

  test("a project past the first page of projects shows its name", async ({
    page,
    api,
  }) => {
    const later: Project = {
      ...sampleProject,
      id: "prj_01jf8k2m4q0000000000000009",
      name: "Warehouse",
    };
    api.set(
      "GET /v1/projects",
      { status: 200, body: listPage([sampleProject], "next") },
      { status: 200, body: listPage([later]) },
    );
    api.set(list, {
      status: 200,
      body: listPage([event(1, { project_id: later.id })]),
    });
    await open(page);
    await expect(
      page.getByRole("table", { name: /Audit events/ }),
    ).toContainText("Warehouse");
  });

  test("the sheet opens from a row, shows the diff, and gives focus back on close", async ({
    page,
    api,
  }) => {
    api.set(list, { status: 200, body: listPage(sample) });
    await open(page);

    const link = page.getByRole("link", { name: "project.renamed" });
    await link.focus();
    await page.keyboard.press("Enter");
    const sheet = page.getByRole("dialog", { name: "Audit event" });
    await expect(sheet).toBeVisible();
    await expect(page).toHaveURL(new RegExp(`event=${sample[0].id}`));
    await expect(sheet.getByRole("row", { name: /name/ })).toContainText(
      "Store",
    );
    await expect(sheet.getByRole("row", { name: /name/ })).toContainText(
      "Shop",
    );
    await expect(
      sheet.getByRole("button", { name: "Copy event ID" }),
    ).toBeVisible();
    await expect(
      sheet.getByRole("button", { name: "Copy request ID" }),
    ).toBeVisible();

    await page.keyboard.press("Escape");
    await expect(sheet).toBeHidden();
    await expect(link).toBeFocused();
    await expect(page).not.toHaveURL(/event=/);

    // A click on the row away from the link opens it too; a created row has no Before column.
    await page
      .getByRole("row", { name: /api_key\.created/ })
      .getByText("Backend")
      .first()
      .click();
    await expect(
      sheet.getByRole("heading", { name: "Created with" }),
    ).toBeVisible();
    await expect(
      sheet.getByRole("columnheader", { name: "Before" }),
    ).toHaveCount(0);
  });

  test("a cold address opens the sheet even when the event is not on the page", async ({
    page,
    api,
  }) => {
    const far = event(9, {
      action: "member.removed",
      diff: { before: { role: "viewer" }, after: null },
    });
    api.set(`GET /v1/audit_events/${far.id}`, { status: 200, body: far });
    await open(page, `?event=${far.id}`);
    const sheet = page.getByRole("dialog", { name: "Audit event" });
    await expect(sheet).toContainText("member.removed");
    await expect(sheet.getByRole("heading", { name: "Removed" })).toBeVisible();
  });

  test("a gone event and a malformed event say so, and a malformed one is never sent", async ({
    page,
    api,
  }) => {
    const gone = "aud_01jf8k2m4q0000000000000077";
    api.set(
      `GET /v1/audit_events/${gone}`,
      problem(404, "audit_event.not_found", "No audit event has this ID."),
    );
    await open(page, `?event=${gone}`);
    await expect(
      page.getByText("This event no longer exists. It may have been trimmed."),
    ).toBeVisible();

    await open(page, "?event=aud_nope");
    await expect(
      page.getByText("This event no longer exists. It may have been trimmed."),
    ).toBeVisible();
    expect(
      api.requests.filter((r) => r.path.startsWith("/v1/audit_events/")),
    ).toHaveLength(1);
  });

  test("the Filter by actions keep the other filters and clear the one they replace", async ({
    page,
    api,
  }) => {
    api.set(list, { status: 200, body: listPage(sample) });
    await open(page, "?action=project.*&actor_type=account");

    await page.getByRole("link", { name: "project.renamed" }).click();
    await page.getByRole("button", { name: "Filter by this actor" }).click();
    await expect(page).toHaveURL(new RegExp(`actor_id=${signedIn.account.id}`));
    await expect(page).not.toHaveURL(/actor_type=/);
    await expect(page).toHaveURL(/action=project\.\*/);
    await expect(page).not.toHaveURL(/event=/);

    await page.getByRole("link", { name: "account.sign_in_failed" }).click();
    await page.getByRole("button", { name: "Filter by this actor" }).click();
    await expect(page).toHaveURL(/actor_type=anonymous/);
    await expect(page).not.toHaveURL(/actor_id=/);

    await page.getByRole("link", { name: "account.sign_in_failed" }).click();
    await page.getByRole("button", { name: "Filter by this target" }).click();
    await expect(page).toHaveURL(/target_type=account/);
    await expect(page).not.toHaveURL(/target_id=/);
    await expect(
      page.getByRole("button", { name: "Filter by this request" }),
    ).toHaveCount(0);

    await page.getByRole("link", { name: "project.renamed" }).click();
    await page.getByRole("button", { name: "Filter by this request" }).click();
    await expect(page).toHaveURL(/request_id=req_01jf8k2m4q0000000000000000/);
    await expect(page).toHaveURL(/actor_type=anonymous/);
  });

  test("Refresh goes back to the first page; focus reloads only one page with no sheet", async ({
    page,
    api,
  }) => {
    api.set(
      list,
      { status: 200, body: listPage(sample.slice(0, 2), "cursor-1") },
      { status: 200, body: listPage(sample.slice(2)) },
    );
    await open(page);
    await page.getByRole("button", { name: "Load more" }).click();
    await expect(page.getByText("Showing 4 events.")).toBeVisible();

    const focus = () =>
      page.evaluate(() => {
        window.dispatchEvent(new Event("visibilitychange"));
        window.dispatchEvent(new Event("focus"));
      });
    const loaded = api.sent(list).length;
    await focus();
    await page.waitForTimeout(300);
    expect(api.sent(list)).toHaveLength(loaded);

    api.set(list, {
      status: 200,
      body: listPage(sample.slice(0, 2), "cursor-1"),
    });
    await page.getByRole("button", { name: "Refresh" }).click();
    await expect.poll(() => api.sent(list).length).toBe(loaded + 1);
    expect(
      new URLSearchParams(api.sent(list).at(-1)?.search).get("cursor"),
    ).toBeNull();
    await expect(
      page.getByText("Showing 2 events, newest first. More are older."),
    ).toBeVisible();

    await focus();
    await expect.poll(() => api.sent(list).length).toBe(loaded + 2);
  });

  test("under 640px the table shows Time, Actor and Action only", async ({
    page,
    api,
  }) => {
    api.set(list, { status: 200, body: listPage(sample) });
    await page.setViewportSize({ width: 375, height: 800 });
    await open(page);
    await expect(
      page.getByRole("columnheader", { name: "Target" }),
    ).toBeHidden();
    await expect(
      page.getByRole("columnheader", { name: "Action" }),
    ).toBeVisible();
    // Every column fits on a phone: the table needs no sideways scroll.
    expect(
      await page
        .getByRole("table", { name: /Audit events/ })
        .evaluate((table) => {
          const area = table.parentElement as HTMLElement;
          return area.scrollWidth - area.clientWidth;
        }),
    ).toBeLessThanOrEqual(0);
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`axe finds nothing on the list and the sheet in ${colorScheme}`, async ({
      page,
      api,
    }) => {
      api.set(list, { status: 200, body: listPage(sample) });
      await page.emulateMedia({ colorScheme });
      await open(page, "?action=Bad!.x&range=7d");
      for (const step of ["list", "sheet"] as const) {
        if (step === "sheet") {
          await open(page, `?event=${sample[0].id}`);
          await expect(
            page.getByRole("dialog", { name: "Audit event" }),
          ).toBeVisible();
        }
        const results = await new AxeBuilder({ page })
          .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
          .analyze();
        expect(
          results.violations.map((v) => ({
            id: v.id,
            nodes: v.nodes.map((n) => n.target),
          })),
        ).toEqual([]);
      }
    });
  }
});

test("someone who is not an admin sees a message and no audit call is made", async ({
  page,
  api,
}) => {
  api.set("GET /v1/account/session", {
    status: 200,
    body: { ...signedIn, role: "developer" },
  });
  await open(page);
  await expect(
    page.getByRole("heading", { name: "Only admins can read the audit log." }),
  ).toBeVisible();
  expect(
    api.requests.filter((r) => r.path.startsWith("/v1/audit_events")),
  ).toHaveLength(0);
});
