// Joins a document's presence and broadcast rooms, shows who is there, and sends the cursor every second.
// It runs in Node 22 or newer, or a browser, where WebSocket is global.
const origin = "wss://orvano.example.com";
const project = "prj_01jf8k2m4q0000000000000000";
// An end user's access token: with no room rule, only signed in users may join and send.
const accessToken = process.env.ORVANO_ACCESS_TOKEN;
const doc = "doc_42";

type Member = {
  key: string; // new on each join, stable through updates
  caller: { type: string; user_id: string | null };
  state: { name: string; color: string };
  self?: true; // only in frames to your own connection
};

type ServerMessage =
  | { type: "ready"; limits: { max_presence_state_bytes: number } }
  | { type: "subscribed"; id: string; channel: string }
  | { type: "unsubscribed"; id: string; reason: string }
  | {
      type: "presence";
      id: string;
      room: string;
      event: "sync" | "join" | "update" | "leave";
      members: Member[];
    }
  | {
      type: "broadcast";
      id: string;
      room: string;
      event: string;
      payload: unknown;
      from: { type: string; user_id: string | null };
    }
  | {
      type: "error";
      code: string;
      message: string;
      hint: string | null;
      id: string | null;
    }
  | { type: "pong" };

const socket = new WebSocket(
  `${origin}/v1/realtime?project=${project}`,
  "orvano.v1",
);
const send = (message: object) => socket.send(JSON.stringify(message));
const here = new Map<string, Member>();
let cursorTimer: ReturnType<typeof setInterval> | undefined;

socket.addEventListener("open", () => {
  send(accessToken ? { type: "auth", token: accessToken } : { type: "auth" });
});

socket.addEventListener("message", (message: MessageEvent<string>) => {
  const received = JSON.parse(message.data) as ServerMessage;
  switch (received.type) {
    case "ready":
      send({ type: "subscribe", id: "who", channel: `presence.${doc}` });
      send({ type: "subscribe", id: "live", channel: `broadcast.${doc}` });
      break;
    case "subscribed":
      if (received.id === "who") {
        // Track this connection with a small state; send it again to update, or null to leave.
        send({
          type: "presence",
          id: "who",
          state: { name: "Ada", color: "#3b82f6" },
        });
      } else {
        cursorTimer = setInterval(() => {
          const x = Math.round(Math.random() * 800);
          send({
            type: "broadcast",
            id: "live",
            event: "cursor",
            payload: { x, y: 120 },
          });
        }, 1000);
      }
      break;
    case "presence":
      if (received.event === "sync") {
        here.clear();
      }
      for (const member of received.members) {
        if (received.event === "leave") {
          here.delete(member.key);
        } else {
          here.set(member.key, member);
        }
      }
      console.log(
        `${received.event}: ${[...here.values()].map((m) => `${m.state.name}${m.self ? " (you)" : ""}`).join(", ") || "nobody"}`,
      );
      break;
    case "broadcast":
      // Never your own: a broadcast goes to everyone else in the room.
      console.log(
        `${received.from.user_id ?? received.from.type} sent ${received.event}`,
        received.payload,
      );
      break;
    case "unsubscribed":
      // realtime.channel_forbidden: a room rule or label change took the room away.
      console.log(`Subscription ${received.id} ended: ${received.reason}.`);
      break;
    case "error":
      // realtime.room_rate_limited drops only that message; slow down and keep going.
      console.error(
        `${received.code}: ${received.message} ${received.hint ?? ""}`,
      );
      break;
  }
});

socket.addEventListener("close", (closed: CloseEvent) => {
  // Closing the socket removes you from every room; the others get a leave.
  clearInterval(cursorTimer);
  console.log(`Closed with ${closed.code} ${closed.reason}`);
});
