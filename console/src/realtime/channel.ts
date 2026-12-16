/**
 * The realtime channels the inspector can filter by (spec 0042's grammar, spec 0050, with spec 0094's database):
 * `db.{database}.{table}`, `db.{database}.{table}.{row id}`, `storage.{bucket}` and `account`. Presence and broadcast rooms are never stored, so they are
 * not channels here.
 */
const database = /^[a-z][a-z0-9_]{0,31}$/;
const table = /^[a-z][a-z0-9_]{0,62}$/;
const row = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const bucket = /^[a-z0-9][a-z0-9_-]{0,62}$/;

/** Why `text` is not a channel the inspector can read, or null when it is one. */
export function channelProblem(text: string): string | null {
  if (text === "account") {
    return null;
  }
  if (text.startsWith("presence.") || text.startsWith("broadcast.")) {
    return "Presence and broadcast rooms are not stored, so the inspector cannot show them.";
  }
  if (
    text.startsWith("storage.") &&
    bucket.test(text.slice("storage.".length))
  ) {
    return null;
  }
  if (text.startsWith("db.") && text.length <= 200) {
    const [db, name, id, ...rest] = text.slice("db.".length).split(".");
    if (
      rest.length === 0 &&
      db !== undefined &&
      database.test(db) &&
      name !== undefined &&
      table.test(name) &&
      (id === undefined || row.test(id))
    ) {
      return null;
    }
  }
  return "Use db.database.table, db.database.table.row-id, storage.bucket or account.";
}
