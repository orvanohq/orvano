import type { Page } from "@playwright/test";

import type { Migration } from "@orvano/management";

import { sampleMigration, type ApiMock } from "./fixtures";
import { projectPath } from "./helpers";

/** A table page's address (spec 0034, AC-1): `schema/`, `permissions/` or `indexes/` with `?table=`. */
export const tablePath = (
  tab: "schema" | "permissions" | "indexes",
  table: string,
) => `${projectPath(`/project/database/${tab}/`)}&table=${table}`;

/** The Migrations page's address, with an optional query (`&status=planned`). */
export const migrationsPath = (query = "") =>
  `${projectPath("/project/database/migrations/")}${query}`;

export const plansKey = "POST /v1/db/default/migrations";
export const applyKey = (id: string) =>
  `POST /v1/db/default/migrations/${id}/apply`;
export const discardKey = (id: string) =>
  `DELETE /v1/db/default/migrations/${id}`;

/** Answers the next plan with `plan` (201), its apply with the applied migration and its discard with 204. */
export function answerPlan(api: ApiMock, plan: Migration = sampleMigration()) {
  api.set(plansKey, { status: 201, body: plan });
  api.set(applyKey(plan.id), {
    status: 200,
    body: { ...plan, status: "applied", version: plan.base_version + 1 },
  });
  api.set(discardKey(plan.id), { status: 204 });
}

/** The review dialog. */
export const review = (page: Page) =>
  page.getByRole("dialog", { name: "Review migration" });

/** The body sent with the last request for `key`. */
export function lastBody(api: ApiMock, key: string) {
  const sent = api.sent(key);
  return sent[sent.length - 1]?.body as Record<string, unknown> | undefined;
}
