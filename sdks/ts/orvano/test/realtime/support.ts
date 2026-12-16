// A fake socket, a fake clock and a fake credential source for the realtime unit tests (spec 0048).

import type {
  RealtimeAuth,
  RealtimeAuthChange,
} from "../../src/core/realtime/auth.ts";
import {
  createRealtime,
  type OrvanoRealtime,
  type RealtimeSeams,
  type WebSocketEventLike,
  type WebSocketLike,
} from "../../src/core/realtime/realtime.ts";

export const project = "prj_01realtime";
export const base = "https://orvano.example.com";

type Listener = (event: unknown) => void;

/** A socket the test drives: it opens, receives frames and closes when told. */
export class FakeSocket implements WebSocketLike {
  readyState = 0;
  readonly url: string;
  readonly protocols: string | string[];
  readonly sent: string[] = [];
  closedWith: { code?: number; reason?: string } | null = null;
  readonly #listeners = new Map<string, Set<Listener>>();

  constructor(url: string, protocols: string | string[]) {
    this.url = url;
    this.protocols = protocols;
    FakeSocket.all.push(this);
  }

  static all: FakeSocket[] = [];

  static get last(): FakeSocket {
    const socket = FakeSocket.all.at(-1);
    if (socket === undefined) {
      throw new Error("No socket was opened.");
    }
    return socket;
  }

  /** Answer every ping with a pong at once, as a live server does. */
  static autoPong = false;

  send(data: string): void {
    if (this.readyState !== 1) {
      throw new Error("send on a socket that is not open");
    }
    if (FakeSocket.autoPong && data === '{"type":"ping"}') {
      this.receive({ type: "pong", cursor: "rsm_pong" });
      return;
    }
    this.sent.push(data);
  }

  close(code?: number, reason?: string): void {
    this.closedWith = { code, reason };
    this.readyState = 3;
  }

  addEventListener(
    type: string,
    listener: (event: WebSocketEventLike) => void,
  ): void {
    let set = this.#listeners.get(type);
    if (set === undefined) {
      set = new Set();
      this.#listeners.set(type, set);
    }
    set.add(listener as Listener);
  }

  removeEventListener(
    type: string,
    listener: (event: WebSocketEventLike) => void,
  ): void {
    this.#listeners.get(type)?.delete(listener as Listener);
  }

  listenerCount(): number {
    let count = 0;
    for (const set of this.#listeners.values()) {
      count += set.size;
    }
    return count;
  }

  #fire(type: string, event: unknown): void {
    for (const listener of [...(this.#listeners.get(type) ?? [])]) {
      listener(event);
    }
  }

  open(): void {
    this.readyState = 1;
    this.#fire("open", {});
  }

  receive(frame: unknown): void {
    this.#fire("message", {
      data: typeof frame === "string" ? frame : JSON.stringify(frame),
    });
  }

  serverClose(code: number, reason = ""): void {
    this.readyState = 3;
    this.#fire("close", { code, reason });
  }

  /** Every frame the client sent, parsed. */
  frames(): Record<string, unknown>[] {
    return this.sent.map((text) => JSON.parse(text) as Record<string, unknown>);
  }

  types(): string[] {
    return this.frames().map((frame) => String(frame.type));
  }

  /** Frames sent since the last call. */
  #read = 0;
  take(): Record<string, unknown>[] {
    const frames = this.frames().slice(this.#read);
    this.#read = this.sent.length;
    return frames;
  }
}

/** A clock whose timers run only when the test moves time. */
export class FakeClock {
  now = 1_700_000_000_000;
  rnd = 0;
  #next = 1;
  readonly timers = new Map<number, { at: number; fn: () => void }>();

  readonly seams: RealtimeSeams = {
    setTimeout: (fn, ms) => {
      const id = this.#next++;
      this.timers.set(id, { at: this.now + Math.max(0, ms), fn });
      return id;
    },
    clearTimeout: (handle) => {
      this.timers.delete(handle as number);
    },
    random: () => this.rnd,
    now: () => this.now,
  };

  /** Moves time by `ms`, running every timer due on the way, in order. */
  advance(ms: number): void {
    const target = this.now + ms;
    for (;;) {
      let due: [number, { at: number; fn: () => void }] | undefined;
      for (const entry of this.timers) {
        if (
          entry[1].at <= target &&
          (due === undefined || entry[1].at < due[1].at)
        ) {
          due = entry;
        }
      }
      if (due === undefined) {
        break;
      }
      this.timers.delete(due[0]);
      this.now = due[1].at;
      due[1].fn();
    }
    this.now = target;
  }

  /** The delay of the next timer, or `undefined`. */
  next(): number | undefined {
    let at: number | undefined;
    for (const timer of this.timers.values()) {
      at = at === undefined ? timer.at : Math.min(at, timer.at);
    }
    return at === undefined ? undefined : at - this.now;
  }
}

/** A credential source the test controls. */
export class FakeAuth implements RealtimeAuth {
  current: string | null = "tok_1";
  readonly renewCalls: [string | null, string][] = [];
  renewWith: (current: string | null, code: string) => Promise<string | null> =
    () => Promise.resolve(this.current);
  readonly #listeners = new Set<(change: RealtimeAuthChange) => void>();

  token(): Promise<string | null> {
    return Promise.resolve(this.current);
  }

  renew(current: string | null, code: string): Promise<string | null> {
    this.renewCalls.push([current, code]);
    return this.renewWith(current, code);
  }

  onChange(listener: (change: RealtimeAuthChange) => void): () => void {
    this.#listeners.add(listener);
    return () => {
      this.#listeners.delete(listener);
    };
  }

  emit(change: RealtimeAuthChange): void {
    for (const listener of this.#listeners) {
      listener(change);
    }
  }
}

/** Lets pending promises run. */
export async function flush(): Promise<void> {
  for (let i = 0; i < 5; i++) {
    await new Promise((resolve) => setImmediate(resolve));
  }
}

export type Rig = {
  realtime: OrvanoRealtime;
  clock: FakeClock;
  auth: FakeAuth;
};

export function rig(auth = new FakeAuth()): Rig {
  FakeSocket.all = [];
  FakeSocket.autoPong = false;
  const clock = new FakeClock();
  const realtime = createRealtime({
    base,
    project,
    auth,
    webSocket: FakeSocket,
    seams: clock.seams,
  });
  return { realtime, clock, auth };
}

export const limits = {
  max_subscriptions: 100,
  max_message_bytes: 16384,
  max_messages_per_window: 100,
  window_seconds: 10,
  max_presence_state_bytes: 1024,
  max_broadcast_bytes: 8192,
  max_room_sends_per_window: 50,
};

export function ready(
  options: {
    cursor?: string;
    userId?: string | null;
    expiresAt?: string | null;
    limits?: Partial<typeof limits>;
  } = {},
): Record<string, unknown> {
  return {
    type: "ready",
    caller: {
      type: options.userId === null ? "guest" : "user",
      user_id: options.userId === undefined ? "usr_1" : options.userId,
    },
    expires_at: options.expiresAt ?? null,
    limits: { ...limits, ...options.limits },
    cursor: options.cursor ?? "rsm_ready",
  };
}

let eventSeq = 0;

export function event(
  subscriptions: string[],
  options: { id?: string; cursor?: string; data?: unknown } = {},
): Record<string, unknown> {
  eventSeq++;
  return {
    type: "event",
    subscriptions,
    cursor: options.cursor ?? `rsm_${String(eventSeq)}`,
    event: {
      id: options.id ?? `evt_${String(eventSeq)}`,
      type: "db.row.created",
      topic: "db.default.notes.created",
      occurred_at: "2026-12-10T10:00:00Z",
      data: options.data ?? { table: "notes", row: { id: String(eventSeq) } },
      truncated: false,
    },
  };
}

/** Opens the socket, answers `auth` with `ready` and lets the client send what follows. */
export async function connect(
  socket: FakeSocket,
  frame: Record<string, unknown> = ready(),
): Promise<void> {
  socket.open();
  await flush();
  socket.receive(frame);
  await flush();
}
