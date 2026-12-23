// Opens a realtime connection, signs in, subscribes to the messages of one room and prints each event.
// It runs in Node 22 or newer, or a browser, where WebSocket is global.
const origin = "wss://orvano.example.com";
const project = "prj_01jf8k2m4q0000000000000000";
// An end user's access token. Leave it out to connect as a guest, who sees what the rules let anyone read.
const accessToken = process.env.ORVANO_ACCESS_TOKEN;

type RealtimeEvent = {
  id: string;
  type: string; // db.row.created, db.row.updated, db.row.deleted or db.row.left
  topic: string;
  occurred_at: string;
  data: {
    table: string;
    row: Record<string, unknown>;
    database: string;
    database_id: string;
    changed?: string[];
  };
  truncated?: true; // the event was too large: data.row holds only the id
};

type ServerMessage =
  | {
      type: "ready";
      caller: { type: string; user_id: string | null };
      expires_at: string | null;
    }
  | { type: "subscribed"; id: string; channel: string }
  | { type: "unsubscribed"; id: string; reason: string }
  | { type: "event"; subscriptions: string[]; event: RealtimeEvent }
  | {
      type: "error";
      code: string;
      message: string;
      hint: string | null;
      id: string | null;
      field: string | null;
    }
  | { type: "pong" };

const socket = new WebSocket(
  `${origin}/v1/realtime?project=${project}`,
  "orvano.v1",
);

socket.addEventListener("open", () => {
  // The first message must be auth, within 10 seconds. Send it again with a fresh token before expires_at.
  socket.send(
    JSON.stringify(
      accessToken ? { type: "auth", token: accessToken } : { type: "auth" },
    ),
  );
});

socket.addEventListener("message", (message: MessageEvent<string>) => {
  const received = JSON.parse(message.data) as ServerMessage;
  switch (received.type) {
    case "ready":
      console.log(
        `Signed in as ${received.caller.type}; renew before ${received.expires_at ?? "never"}.`,
      );
      // Only the room's messages, and only those the table's read rule lets this caller read.
      socket.send(
        JSON.stringify({
          type: "subscribe",
          id: "room",
          channel: "db.default.messages",
          filter: { room_id: 42 },
        }),
      );
      break;
    case "subscribed":
      console.log(`Listening on ${received.channel}.`);
      break;
    case "event":
      console.log(received.event.type, JSON.stringify(received.event.data.row));
      break;
    case "unsubscribed":
      console.log(`Subscription ${received.id} ended: ${received.reason}.`);
      break;
    case "error":
      console.error(
        `${received.code}: ${received.message} ${received.hint ?? ""}`,
      );
      break;
  }
});

socket.addEventListener("close", (closed: CloseEvent) => {
  // 4001: sign in again, then reconnect. 4004: the project is gone, stop. 1001, 4008, 4011, 4029: reconnect after a backoff.
  console.log(`Closed with ${closed.code} ${closed.reason}`);
});
