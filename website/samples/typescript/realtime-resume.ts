// Keeps a list of notes live across dropped connections: it keeps the latest cursor, pings every 20 seconds,
// reconnects with backoff after a drop, and resumes; when the server cannot replay, it fetches again.
// It runs as a guest, so the notes table's read rule must include any. A signed in app sends its access token
// in auth (see the realtime overview) and fetches with its signed in client. Run it with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... node realtime-resume.ts
import { createClient } from "orvano";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
if (!url || !project) {
  console.error(
    "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
  );
  process.exit(1);
}

const client = createClient({ url, project, storage: null });
const socketUrl = `${url.replace(/^http/, "ws")}/v1/realtime?project=${project}`;

type RealtimeEvent = {
  id: string; // evt_…: apply each event once, by this ID
  type: string;
  data: { table?: string; row?: { id: string; title?: string } };
};

type ServerMessage =
  | { type: "ready"; cursor: string }
  | { type: "subscribed"; id: string; channel: string }
  | { type: "unsubscribed"; id: string; reason: string }
  | {
      type: "event";
      subscriptions: string[];
      event: RealtimeEvent;
      cursor: string;
    }
  | { type: "pong"; cursor: string }
  | {
      type: "resumed";
      complete: boolean;
      reason: string | null;
      replayed: number;
      cursor: string;
    }
  | { type: "error"; code: string; message: string; id: string | null };

// Every subscription this client wants; a resume sends them all at once.
const subscriptions = [{ id: "notes", channel: "db.default.notes" }];
const notes = new Map<string, string>();
const applied = new Set<string>();
let cursor: string | undefined;
let attempt = 0;

async function fetchNotes(): Promise<void> {
  const page = await client.row.list("default", "notes", {
    select: "id,title",
    limit: 100,
  });
  notes.clear();
  for (const note of page.data) {
    notes.set(String(note.id), String(note.title));
  }

  console.log(`Fetched ${notes.size} notes.`);
}

function apply(event: RealtimeEvent): void {
  if (applied.has(event.id)) {
    return; // a resume can send an event you already have
  }

  applied.add(event.id);
  const row = event.data.row;
  if (!row) {
    return;
  }

  if (event.type === "db.row.deleted" || event.type === "db.row.left") {
    notes.delete(row.id);
  } else {
    notes.set(row.id, row.title ?? "");
  }
}

function connect(): void {
  const socket = new WebSocket(socketUrl, "orvano.v1");
  const send = (message: object) => socket.send(JSON.stringify(message));
  let ping: ReturnType<typeof setInterval> | undefined;

  socket.addEventListener("open", () => {
    send({ type: "auth" });
    ping = setInterval(() => send({ type: "ping" }), 20_000);
  });

  socket.addEventListener("message", (message: MessageEvent<string>) => {
    const received = JSON.parse(message.data) as ServerMessage;
    switch (received.type) {
      case "ready":
        attempt = 0;
        if (cursor) {
          // Back after a drop: one resume with every subscription and the latest cursor.
          send({ type: "resume", cursor, subscriptions });
        } else {
          cursor = received.cursor;
          for (const subscription of subscriptions) {
            send({ type: "subscribe", ...subscription });
          }

          void fetchNotes();
        }
        break;
      case "event":
        apply(received.event);
        cursor = received.cursor;
        break;
      case "pong":
        cursor = received.cursor;
        break;
      case "resumed":
        cursor = received.cursor;
        if (received.complete) {
          console.log(`Caught up: ${received.replayed} events replayed.`);
        } else {
          // realtime.resume_expired, _changed, _invalid or _unavailable: the subscriptions are live, fetch again.
          console.log(`Could not replay (${received.reason}); fetching again.`);
          void fetchNotes();
        }
        break;
      case "error":
        console.error(`${received.code}: ${received.message}`);
        break;
    }
  });

  socket.addEventListener("close", (closed: CloseEvent) => {
    clearInterval(ping);
    if (closed.code === 4004) {
      return; // the project was deleted
    }

    // Back off with jitter, so a server restart does not bring every client back at once.
    const delay = Math.min(30_000, 500 * 2 ** attempt) * (0.5 + Math.random());
    attempt += 1;
    console.log(
      `Closed with ${closed.code}; reconnecting in ${Math.round(delay)} ms.`,
    );
    setTimeout(connect, delay);
  });
}

connect();
