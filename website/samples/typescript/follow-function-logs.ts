// Follows one function's logs the way the console's Logs tab does: every read asks for the newest 200 entries with
// no since or until, so the server's own clock sets the window, and keeps reading back while entries are newer than
// the newest seen minus 6 minutes (a run's lines arrive when it ends). It never prints an entry twice. It runs with a
// CLI login token or an agent token holding logs.read:
//   ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=ora_... ORVANO_PROJECT=prj_... ORVANO_FUNCTION=fnc_... node follow-function-logs.ts
import { createTransport, OrvanoApiError, type Page } from "orvano";

type LogEntry = {
  id: string;
  at: string;
  level: string;
  message: string;
  run_id: string | null;
};

const url = process.env.ORVANO_URL;
const token = process.env.ORVANO_TOKEN;
const project = process.env.ORVANO_PROJECT;
const fn = process.env.ORVANO_FUNCTION;
if (!url || !token || !project || !fn) {
  console.error(
    "Set ORVANO_URL, ORVANO_TOKEN, ORVANO_PROJECT and ORVANO_FUNCTION (the function's fnc_ ID).",
  );
  process.exit(1);
}

const transport = createTransport({
  url,
  project,
  credential: { headers: () => ({ Authorization: `Bearer ${token}` }) },
});

function readPage(cursor: string | undefined): Promise<Page<LogEntry>> {
  return transport.request<Page<LogEntry>>({
    operation: "log.list",
    method: "GET",
    path: "/v1/logs",
    query: { function: fn, order: "desc", limit: 200, cursor },
    authenticated: true,
    projectScope: "required",
    idempotent: false,
    dryRun: false,
    secretResponse: false,
  });
}

const lateWindow = 6 * 60_000;
const seen = new Set<string>();
let newest: number | null = null;

/** Compares two stream IDs (decimal text) as numbers. */
const byId = (a: string, b: string) =>
  a.length - b.length || (a < b ? -1 : a > b ? 1 : 0);

async function poll(): Promise<number> {
  const mark = newest;
  const entries: LogEntry[] = [];
  let cursor: string | undefined;
  let pages = 0;
  for (;;) {
    const page = await readPage(cursor);
    pages += 1;
    entries.push(...page.data);
    const oldest = page.data.at(-1);
    if (
      mark === null ||
      !page.next_cursor ||
      !oldest ||
      Date.parse(oldest.at) < mark - lateWindow ||
      pages === 3
    ) {
      break;
    }
    cursor = page.next_cursor;
  }
  const fresh = entries
    .filter((entry) => !seen.has(entry.id))
    .sort((a, b) => Date.parse(a.at) - Date.parse(b.at) || byId(a.id, b.id));
  for (const entry of fresh) {
    seen.add(entry.id);
    newest = Math.max(newest ?? 0, Date.parse(entry.at));
    const run = entry.run_id ? ` ${entry.run_id}` : "";
    console.log(`${entry.at} ${entry.level}${run} ${entry.message}`);
  }
  return pages;
}

for (;;) {
  try {
    const pages = await poll();
    await new Promise((done) => setTimeout(done, pages > 1 ? 6_000 : 3_000));
  } catch (error) {
    if (error instanceof OrvanoApiError && error.status === 429) {
      await new Promise((done) =>
        setTimeout(done, (error.retryAfter ?? 1) * 1_000),
      );
      continue;
    }
    throw error;
  }
}
