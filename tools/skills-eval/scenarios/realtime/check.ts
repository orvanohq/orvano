// The realtime scenario (spec 0081): /live lists the messages and shows a new one within 15 seconds, with no
// navigation in between.

import type { CheckContext } from "../../src/checks.ts";

export default async function check(t: CheckContext): Promise<void> {
  const { baseUrl } = await t.startApp();
  const page = await t.page();
  const response = await page.goto(`${baseUrl}/live`);
  t.expect(
    "live_page",
    response?.ok() === true,
    `GET /live answered ${response?.status() ?? "nothing"}`,
  );

  const list = page.getByRole("list", { name: "Messages" });
  const existing = await list
    .getByText("Existing eval message")
    .waitFor({ timeout: 15_000 })
    .then(
      () => true,
      () => false,
    );
  t.expect(
    "messages_list",
    existing,
    existing
      ? 'the list named "Messages" shows the existing message'
      : 'no list named "Messages" with the existing message on /live',
  );

  // A marker on the window proves the new message arrived without a reload or a navigation.
  // String scripts: the checks compile without the DOM types.
  await page.evaluate("globalThis.evalMarker = 1");
  // Give the page a moment to finish subscribing, as a person would not type in the first instant.
  await new Promise((resolve) => setTimeout(resolve, 1_000));
  const shown = async (): Promise<boolean> =>
    (await list.getByText(/Live eval message [12]/).count()) > 0;
  const first = await t.server.send("POST", "/v1/db/default/messages", {
    body: "Live eval message 1",
  });
  t.expect(
    "insert",
    first.status === 201,
    `the check's insert answered ${first.status}`,
  );
  let live = await t.waitFor(shown, 5_000, 250);
  if (!live) {
    await t.server.send("POST", "/v1/db/default/messages", {
      body: "Live eval message 2",
    });
    live = await t.waitFor(shown, 10_000, 250);
  }
  const marker = await page.evaluate("globalThis.evalMarker");
  t.expect(
    "live_update",
    live && marker === 1,
    live
      ? marker === 1
        ? "a new message appeared without a reload"
        : "a new message appeared, but after a reload"
      : "no new message appeared within 15 seconds",
  );
}
