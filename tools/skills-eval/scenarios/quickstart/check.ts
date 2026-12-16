// The quickstart scenario (spec 0081): the home page lists every note, read when the page is requested.

import type { CheckContext } from "../../src/checks.ts";

export default async function check(t: CheckContext): Promise<void> {
  // A note added after the build proves the page reads at request time.
  const added = await t.server.send("POST", "/v1/db/default/notes", {
    title: "Third eval note",
  });
  t.expect(
    "add_note",
    added.status === 201,
    `the check's own note answered ${added.status}`,
  );

  const { baseUrl } = await t.startApp();
  const page = await t.page();
  const response = await page.goto(`${baseUrl}/`);
  t.expect(
    "home_page",
    response?.ok() === true,
    `GET / answered ${response?.status() ?? "nothing"}`,
  );

  const list = page.getByRole("list", { name: "Notes" });
  const found = await list.waitFor({ timeout: 15_000 }).then(
    () => true,
    () => false,
  );
  t.expect(
    "notes_list",
    found,
    found
      ? 'the page has <ul aria-label="Notes">'
      : 'no list named "Notes" on /',
  );

  const items = await list.getByRole("listitem").allInnerTexts();
  const titles = ["First eval note", "Second eval note", "Third eval note"];
  const missing = titles.filter(
    (title) => !items.some((item) => item.includes(title)),
  );
  t.expect(
    "note_titles",
    missing.length === 0,
    missing.length === 0
      ? "every note title is listed, the one added after the build too"
      : `missing: ${missing.join(", ")}; the list shows ${JSON.stringify(items).slice(0, 300)}`,
  );
}
