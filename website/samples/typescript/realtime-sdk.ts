// Live notes with the TypeScript SDK: a signed in user listens to their open notes, writes one, and sees it arrive;
// the client reconnects and resumes on its own. Then two tabs meet in a presence room. Run it with Node 26, which
// has a WebSocket built in (older runtimes pass one with the webSocket option):
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... node realtime-sdk.ts
import { createClient, type RealtimeMessage } from "orvano";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
if (!url || !project) {
  console.error(
    "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
  );
  process.exit(1);
}

const client = createClient({ url, project, storage: null });
await client.auth.signUpWithPassword({
  email: `ada+${crypto.randomUUID()}@example.com`,
  password: "a long sample password",
});

client.realtime.on("status", (status) => {
  console.log(`realtime: ${status}`);
});

// One socket for every channel. A filter keeps only rows whose columns all equal these values.
const notes = client.realtime.channel("db.default.notes", {
  filter: { done: false },
});

// Callbacks: each `on` answers a function that removes the listener. A row event's data is { table, row }: the row
// is event.data.row, not event.data. A deleted row holds only its id.
notes.on("event", (event) => {
  const { row } = event.data as { row: { id: string; title?: string } };
  console.log(`${event.type} ${row.id} ${row.title ?? ""}`);
});
// After a drop the client resumes; when the server could not replay what was missed, fetch the list again.
notes.on("resync", (reason) => {
  console.log(`fetch the notes again (${reason})`);
});
notes.on("error", (error) => {
  console.error(`${error.code}: ${error.message}`);
});

// Fetch once the channel is subscribed, so nothing written in between is missed.
notes.on("status", (status) => {
  if (status === "subscribed") {
    void client.db
      .from("notes")
      .select("id,title")
      .then(({ data }) => {
        console.log(`${String(data.length)} notes on screen`);
      });
    void client.db.from("notes").insert({ title: "Buy milk" });
  }
});

// Or a loop: breaking out of it closes the channel.
async function firstTwo(): Promise<RealtimeMessage[]> {
  const seen: RealtimeMessage[] = [];
  for await (const message of client.realtime.channel("db.default.notes")) {
    seen.push(message);
    if (seen.length === 2) {
      break;
    }
  }
  return seen;
}
void firstTwo();

// Presence: who is here, each with a small state, sent again after every reconnect.
const room = client.realtime.presence("doc.42");
room.track({ name: "Ada" });
room.on("change", ({ event, members }) => {
  console.log(`${event}: ${members.map((m) => String(m.state)).join(", ")}`);
});

// Broadcast: send answers false, sending nothing, until the room is subscribed.
const cursors = client.realtime.broadcast("doc.42");
cursors.on("message", ({ event, payload, from }) => {
  console.log(`${String(from.userId)} sent ${event}`, payload);
});
cursors.on("status", (status) => {
  if (status === "subscribed") {
    cursors.send("cursor", { x: 10, y: 20 });
  }
});

setTimeout(() => {
  // Closes every channel and the socket.
  client.dispose();
}, 10_000);
