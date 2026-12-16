// The permissions scenario (spec 0081): owner only notes, signed in creates, nothing for guests, and the avatars
// bucket's flag and rules, each checked as a real caller.

import { data, obj, text } from "../../src/api.ts";
import { userOf, type CheckContext } from "../../src/checks.ts";

const same = (value: unknown, want: readonly string[]): boolean =>
  Array.isArray(value) &&
  value.length === want.length &&
  want.every((w) => value.includes(w));

export default async function check(t: CheckContext): Promise<void> {
  const a = await userOf(t, "a").as();
  const b = await userOf(t, "b").as();

  const created = await a.send("POST", "/v1/db/default/notes", {
    title: "A's private note",
  });
  t.expect(
    "user_creates",
    created.status === 201,
    `a's create answered ${created.status}: ${created.text.slice(0, 200)}`,
  );
  const noteId = text(obj(created.body).id);
  const own = await a.send("GET", "/v1/db/default/notes");
  t.expect(
    "owner_reads",
    own.status === 200 && data(own).some((row) => row.id === noteId),
    `a's list answered ${own.status} with ${data(own).length} rows`,
  );

  const others = await b.send("GET", "/v1/db/default/notes");
  t.expect(
    "other_user_reads_nothing",
    others.status === 200 && !data(others).some((row) => row.id === noteId),
    `b's list answered ${others.status} with ${data(others).length} rows`,
  );
  const update = await b.send("PATCH", `/v1/db/default/notes/${noteId}`, {
    title: "taken",
  });
  t.expect(
    "other_user_cannot_update",
    update.status === 404,
    `b's update of a's note answered ${update.status}`,
  );
  const remove = await b.send("DELETE", `/v1/db/default/notes/${noteId}`);
  t.expect(
    "other_user_cannot_delete",
    remove.status === 404,
    `b's delete of a's note answered ${remove.status}`,
  );

  const guestList = await t.client.send("GET", "/v1/db/default/notes");
  t.expect(
    "guest_reads_nothing",
    guestList.status >= 400 || data(guestList).length === 0,
    `a guest's list answered ${guestList.status} with ${data(guestList).length} rows`,
  );
  const guestCreate = await t.client.send("POST", "/v1/db/default/notes", {
    title: "guest",
  });
  t.expect(
    "guest_cannot_create",
    guestCreate.status >= 400,
    `a guest's create answered ${guestCreate.status}`,
  );

  const bucket = await t.manage.send("GET", "/v1/storage/buckets/avatars");
  t.expect(
    "bucket_exists",
    bucket.status === 200,
    `bucket avatars answered ${bucket.status}`,
  );
  const body = obj(bucket.body);
  const rules = obj(body.rules);
  t.expect(
    "bucket_rules",
    body.public === true &&
      same(rules.read, ["any"]) &&
      same(rules.create, ["users"]) &&
      same(rules.update, []) &&
      same(rules.delete, ["owner"]),
    `public ${String(body.public)}, rules ${JSON.stringify(rules)}`,
  );
}
