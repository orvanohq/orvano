// Opens the live event inspector of a project and prints its row, file and account events for one minute.
// It runs in the browser on your Orvano console's own address, signed in as a developer or admin, where the session
// cookie is sent. Every open writes a realtime_inspector.opened row to the audit log.
const project = "prj_01jf8k2m4q0000000000000000";

type InspectorSession = {
  cursor: string;
  opened_at: string;
  expires_at: string;
  poll_interval_ms: number;
  max_events: number;
};

type InspectorEvent = {
  id: string;
  type: string;
  topic: string;
  occurred_at: string;
  channels: string[];
  data: Record<string, unknown>;
  truncated?: boolean;
};

type InspectorPage = {
  events: InspectorEvent[];
  cursor: string;
  caught_up: boolean;
  gap: boolean;
};

type Problem = { code: string; detail: string; hint: string };

const headers = {
  Accept: "application/json",
  "Orvano-Project": project,
};

// A console session sends its CSRF token with every POST, read from the session.
async function csrfToken(): Promise<string> {
  const response = await fetch("/v1/account/session", {
    credentials: "same-origin",
    headers: { Accept: "application/json" },
  });
  const session = (await response.json()) as { csrf_token: string };
  return session.csrf_token;
}

async function fail(response: Response): Promise<never> {
  const problem = (await response.json()) as Problem;
  throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
}

async function open(): Promise<InspectorSession> {
  const response = await fetch("/v1/realtime/inspector", {
    method: "POST",
    credentials: "same-origin",
    headers: { ...headers, "Orvano-Csrf": await csrfToken() },
  });
  if (!response.ok) {
    return fail(response);
  }
  return (await response.json()) as InspectorSession;
}

// Only the posts table's created and deleted rows. Leave channel and types out to see every event.
async function read(cursor: string): Promise<InspectorPage | "busy"> {
  const query = new URLSearchParams({
    cursor,
    channel: "db.default.posts",
    types: "db.row.created,db.row.deleted",
  });
  const response = await fetch(`/v1/realtime/inspector/events?${query}`, {
    credentials: "same-origin",
    headers,
  });
  if (response.status === 503 || response.status === 429) {
    return "busy";
  }
  if (!response.ok) {
    // realtime.inspector_expired (410) after an hour: open a new inspector.
    return fail(response);
  }
  return (await response.json()) as InspectorPage;
}

const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

const session = await open();
let cursor = session.cursor;
const until = Date.now() + 60_000;

while (Date.now() < until) {
  const page = await read(cursor);
  if (page === "busy") {
    await wait(1_000);
    continue;
  }
  if (page.gap) {
    console.log("Events were skipped. Reading on from now.");
  }
  for (const event of page.events) {
    console.log(event.occurred_at, event.type, event.channels[0], event.data);
  }
  cursor = page.cursor;
  // Behind the log head: read again at once. Caught up: wait one interval.
  if (page.caught_up) {
    await wait(session.poll_interval_ms);
  }
}
