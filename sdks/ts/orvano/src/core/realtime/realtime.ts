// The realtime client (spec 0048): one socket per client, opened with the first channel and closed a second after
// the last. It signs in with `auth`, subscribes or resumes, keeps the cursor, pings, renews the credential, and after
// a drop reconnects with backoff and resumes, so each channel gets every event once or a `resync`.

import type { RealtimeAuth, RealtimeAuthChange } from "./auth.ts";
import {
  BroadcastCore,
  BroadcastHandle,
  DataCore,
  DataHandle,
  PresenceCore,
  PresenceHandle,
  checkFrame,
  type AnyCore,
  type BroadcastChannel,
  type ChannelFilter,
  type ChannelHost,
  type PresenceChannel,
  type RealtimeChannel,
  type RealtimeEvent,
} from "./channels.ts";
import { OrvanoRealtimeError } from "./errors.ts";
import {
  defaultLimits,
  isDataChannel,
  isRoom,
  parseFrame,
  realtimeProtocol,
  takesFilter,
  utf8Length,
  type RealtimeLimits,
  type ServerFrame,
} from "./protocol.ts";
import { browserGlobals } from "../runtime.ts";

/** Where the realtime client is (AC-15). */
export type RealtimeStatus =
  | "idle"
  | "connecting"
  | "connected"
  | "reconnecting"
  | "disconnected"
  | "failed";

/**
 * The part of a standard WebSocket the SDK uses, so the browser's, Node's, Deno's, Bun's and the `ws` package's all
 * fit without the DOM types.
 */
export interface WebSocketLike {
  readonly readyState: number;
  send(data: string): void;
  close(code?: number, reason?: string): void;
  addEventListener(
    type: "open" | "message" | "close" | "error",
    listener: (event: WebSocketEventLike) => void,
  ): void;
  removeEventListener(
    type: "open" | "message" | "close" | "error",
    listener: (event: WebSocketEventLike) => void,
  ): void;
}

/** A socket event as the SDK reads it: `data` on a message, `code` and `reason` on a close. */
export type WebSocketEventLike = { readonly type: string };

/** A WebSocket class, such as `globalThis.WebSocket` or the `ws` package's `WebSocket`. */
export type WebSocketConstructor = new (
  url: string,
  protocols: string | string[],
) => WebSocketLike;

/** `client.realtime`: live channels over one socket (spec 0048). */
export interface OrvanoRealtime {
  /** Where the connection is. */
  readonly status: RealtimeStatus;
  /** The last error that stopped or dropped the connection, or `null`. */
  readonly error: OrvanoRealtimeError | null;
  /**
   * Opens a data channel: `db.{database}.{table}` (with an optional `filter` of 1 to 8 columns that must all equal their
   * value), `db.{database}.{table}.{row_id}`, `storage.{bucket}` or `account`. Throws `TypeError` for any other name.
   */
  channel(name: string, options?: { filter?: ChannelFilter }): RealtimeChannel;
  /** Opens a handle on the presence room `presence.{room}`. */
  presence(room: string): PresenceChannel;
  /** Opens a handle on the broadcast room `broadcast.{room}`. */
  broadcast(room: string): BroadcastChannel;
  /** Calls `fn` on every status change. Answers a function that removes it. */
  on(type: "status", fn: (status: RealtimeStatus) => void): () => void;
  /** Calls `fn` with an error the server sent about the connection that did not close it. */
  on(type: "error", fn: (error: OrvanoRealtimeError) => void): () => void;
  /** Connects again after `disconnect()` or a stop, at once, skipping a backoff wait. */
  connect(): void;
  /** Closes the socket and stays offline until `connect()`; channels, the cursor and tracked states are kept. */
  disconnect(): void;
  /** Closes every channel and the socket for good. */
  close(): void;
}

/** Timers, randomness and the clock, which tests replace. */
export type RealtimeSeams = {
  readonly setTimeout: (fn: () => void, ms: number) => unknown;
  readonly clearTimeout: (handle: unknown) => void;
  readonly random: () => number;
  readonly now: () => number;
};

/** What `createRealtime` takes. */
export type RealtimeOptions = {
  /** The client's checked base URL (`""` for the page's own origin). */
  readonly base: string;
  readonly project: string;
  readonly auth: RealtimeAuth;
  readonly webSocket?: WebSocketConstructor | undefined;
  readonly seams?: RealtimeSeams | undefined;
};

/** The timings of the realtime client: constants, not options (spec 0048, *Configuration required*). */
export const realtimeTimings = {
  pingMs: 20_000,
  pingJitterMs: 5_000,
  pongTimeoutMs: 25_000,
  openTimeoutMs: 10_000,
  readyTimeoutMs: 25_000,
  backoffBaseMs: 1_000,
  backoffMaxMs: 30_000,
  rateLimitedMinMs: 5_000,
  stableMs: 10_000,
  renewMarginMs: 90_000,
  renewMinMs: 5_000,
  lingerMs: 1_000,
  pacingReserve: 10,
} as const;

const defaultSeams: RealtimeSeams = {
  setTimeout: (fn, ms) => globalThis.setTimeout(fn, ms),
  clearTimeout: (handle) => {
    globalThis.clearTimeout(handle as ReturnType<typeof setTimeout>);
  },
  random: () => Math.random(),
  now: () => Date.now(),
};

/** The socket URL for a client's base URL (AC-1): `ws` for `http`, `wss` for `https`, the page's origin for `""`. */
export function realtimeUrl(base: string, project: string): string {
  let origin = base;
  if (origin === "") {
    const href = browserGlobals().location?.href;
    if (typeof href !== "string") {
      throw new TypeError(
        'A url of "/" needs a browser page; give the Orvano URL instead.',
      );
    }
    origin = new URL(href).origin;
  }
  const url = new URL(`${origin}/v1/realtime`);
  url.protocol = url.protocol === "https:" ? "wss:" : "ws:";
  url.searchParams.set("project", project);
  return url.toString();
}

type Phase = "none" | "opening" | "authing" | "resuming" | "live";
type TimerName =
  | "retry"
  | "open"
  | "ping"
  | "pong"
  | "renew"
  | "stable"
  | "linger"
  | "pace"
  | "notice";

const looksLikeCode = /^[a-z][a-z_]*\.[a-z_.]+$/;

/** Codes the SDK gives a close the server named no code for (AC-7). */
function closeCode(code: number): string {
  switch (code) {
    case 1003:
      return "sdk.binary_frame";
    case 1009:
      return "sdk.frame_too_large";
    case 4001:
      return "realtime.token_invalid";
    case 4003:
      return "realtime.caller_changed";
    case 4004:
      return "realtime.project_gone";
    case 4008:
      return "realtime.too_slow";
    case 4011:
      return "realtime.restarted";
    case 4029:
      return "realtime.rate_limited";
    default:
      return "sdk.connection_lost";
  }
}

function sdkError(code: string, message: string, closeCode: number | null) {
  return new OrvanoRealtimeError({ code, message, closeCode });
}

function checkFilter(name: string, filter: unknown): ChannelFilter | null {
  if (filter === undefined || filter === null) {
    return null;
  }
  if (!takesFilter(name)) {
    throw new TypeError(
      `Only a db.{database}.{table} channel takes a filter; "${name}" does not.`,
    );
  }
  if (typeof filter !== "object" || Array.isArray(filter)) {
    throw new TypeError("A filter must be an object of column values.");
  }
  const entries = Object.entries(filter as Record<string, unknown>);
  if (entries.length < 1 || entries.length > 8) {
    throw new TypeError("A filter has 1 to 8 columns.");
  }
  for (const [column, value] of entries) {
    if (
      value !== null &&
      typeof value !== "string" &&
      !Number.isFinite(value) &&
      typeof value !== "boolean"
    ) {
      throw new TypeError(
        `The filter value of "${column}" must be a string, a number (not NaN or infinite), a boolean or null.`,
      );
    }
  }
  return Object.freeze(Object.fromEntries(entries)) as ChannelFilter;
}

/** Builds a realtime client. It sends nothing until the first channel opens. */
export function createRealtime(options: RealtimeOptions): OrvanoRealtime {
  return new Realtime(options);
}

/** A room message that waits for the send window to move (AC-14). */
type RoomFrame = { readonly core: AnyCore; readonly text: string };

class Realtime implements OrvanoRealtime, ChannelHost {
  readonly #base: string;
  readonly #project: string;
  readonly #auth: RealtimeAuth;
  readonly #webSocket: WebSocketConstructor | undefined;
  readonly #seams: RealtimeSeams;
  readonly #listeners = new Map<string, Set<(value: never) => void>>();
  readonly #timers = new Map<TimerName, unknown>();
  readonly #cores = new Map<string, AnyCore>();
  readonly #rooms = new Map<string, PresenceCore | BroadcastCore>();
  readonly #offAuth: () => void;
  #offOnline: (() => void) | null = null;

  #status: RealtimeStatus = "idle";
  #error: OrvanoRealtimeError | null = null;
  #nextId = 1;
  #closedForGood = false;
  #disconnected = false;
  #stopped = false;
  /** Raised by `disconnect()`, `close()` and identity changes, so an async step started before drops its result. */
  #flight = 0;
  /** An async step (a 4001 renew) owns the next open. */
  #pendingOpen = false;

  #socket: WebSocketLike | null = null;
  #detach: (() => void) | null = null;
  #generation = 0;
  #phase: Phase = "none";
  #cursor: string | null = null;
  #limits: RealtimeLimits = defaultLimits;
  #socketToken: string | null = null;
  /** `ready.caller.user_id` of the current socket, or of the last one when none is open. */
  #socketUser: string | null | undefined = undefined;
  /** The user the source last reported, `undefined` before its first change. */
  #authUser: string | null | undefined = undefined;
  #expiresAt: number | null = null;
  #renewing = false;
  #renewQueued = false;
  /** A renew that came up during a resume, and whether it was forced; `null` for none. */
  #renewAfterResume: boolean | null = null;
  #attempt = 0;
  #refusals = 0;
  #closeError: OrvanoRealtimeError | null = null;
  readonly #resumeIds = new Set<string>();
  #held: string[] = [];
  /** What waits for the send window to move: a ping, the client's own frames, then the rooms' messages (AC-14). */
  #pingWaits = false;
  #ownFrames: string[] = [];
  #roomFrames: RoomFrame[] = [];
  #sentAt: number[] = [];

  constructor(options: RealtimeOptions) {
    this.#base = options.base;
    this.#project = options.project;
    this.#auth = options.auth;
    this.#webSocket = options.webSocket;
    this.#seams = options.seams ?? defaultSeams;
    this.#offAuth = this.#auth.onChange((change) => {
      this.#authChanged(change);
    });
  }

  // ---- OrvanoRealtime

  get status(): RealtimeStatus {
    return this.#status;
  }

  get error(): OrvanoRealtimeError | null {
    return this.#error;
  }

  channel(name: string, options?: { filter?: ChannelFilter }): RealtimeChannel {
    this.#checkUsable();
    if (typeof name !== "string" || !isDataChannel(name)) {
      throw new TypeError(
        `${JSON.stringify(name)} is not a data channel: use db.{database}.{table}, db.{database}.{table}.{row_id}, storage.{bucket} or account.`,
      );
    }
    const core = new DataCore(
      this,
      this.#newId(),
      name,
      checkFilter(name, options?.filter),
    );
    this.#cores.set(core.id, core);
    const handle = new DataHandle(core);
    this.#opened(core);
    return handle;
  }

  presence(room: string): PresenceChannel {
    const core = this.#room(room, "presence");
    return new PresenceHandle(core as PresenceCore);
  }

  broadcast(room: string): BroadcastChannel {
    const core = this.#room(room, "broadcast");
    return new BroadcastHandle(core as BroadcastCore);
  }

  on(type: "status" | "error", fn: (value: never) => void): () => void {
    let set = this.#listeners.get(type);
    if (set === undefined) {
      set = new Set();
      this.#listeners.set(type, set);
    }
    const entry = (value: never): void => {
      fn(value);
    };
    set.add(entry);
    return () => {
      set.delete(entry);
    };
  }

  connect(): void {
    if (this.#closedForGood) {
      return;
    }
    this.#disconnected = false;
    if (this.#stopped) {
      this.#stopped = false;
      this.#refusals = 0;
      this.#attempt = 0;
    }
    if (this.#timers.has("retry")) {
      this.#open();
      return;
    }
    if (this.#socket !== null || this.#pendingOpen) {
      return;
    }
    if (this.#activeCount() === 0) {
      this.#setStatus("idle");
      return;
    }
    this.#open();
  }

  disconnect(): void {
    if (this.#closedForGood) {
      return;
    }
    this.#disconnected = true;
    this.#flight++;
    this.#pendingOpen = false;
    this.#clearTimer("retry");
    this.#clearTimer("linger");
    this.#abandon(1000, "sdk.disconnect");
    this.#setStatus("disconnected");
  }

  close(): void {
    if (this.#closedForGood) {
      return;
    }
    this.#closedForGood = true;
    this.#flight++;
    this.#pendingOpen = false;
    this.#abandon(1000, "sdk.closed");
    for (const core of [...this.#cores.values()]) {
      core.close();
    }
    this.#cores.clear();
    this.#rooms.clear();
    for (const name of [...this.#timers.keys()]) {
      this.#clearTimer(name);
    }
    this.#offAuth();
    this.#offOnline?.();
    this.#offOnline = null;
    this.#cursor = null;
    this.#setStatus("idle");
  }

  // ---- ChannelHost

  closed(core: AnyCore): void {
    if (this.#cores.get(core.id) === core) {
      this.#cores.delete(core.id);
    }
    if (this.#rooms.get(core.name) === core) {
      this.#rooms.delete(core.name);
    }
    if (this.#closedForGood) {
      return;
    }
    // Sent on this socket (or in its resume): the server holds it, so unsubscribe it, after `resumed` when resuming.
    if (this.#socket !== null && core.sentOn === this.#generation) {
      const text = JSON.stringify({ type: "unsubscribe", id: core.id });
      if (this.#phase === "resuming") {
        this.#held.push(text);
      } else {
        // What a broadcast room accepted goes before its end; a presence state would be gone with it.
        const mine = this.#roomFrames.filter((frame) => frame.core === core);
        this.#roomFrames = this.#roomFrames.filter(
          (frame) => frame.core !== core,
        );
        if (core.kind === "broadcast") {
          this.#ownFrames.push(...mine.map((frame) => frame.text));
        }
        this.#sendText(text);
      }
    }
    core.sentOn = -1;
    this.#maybeIdle();
  }

  sendRoomFrame(core: AnyCore, frame: Record<string, unknown>): boolean {
    if (
      this.#socket === null ||
      this.#phase !== "live" ||
      core.status !== "subscribed" ||
      core.sentOn !== this.#generation
    ) {
      return false;
    }
    const text = JSON.stringify(frame);
    checkFrame(text, this.#limits);
    return this.#sendRoom(core, text);
  }

  limits(): RealtimeLimits {
    return this.#limits;
  }

  // ---- Channels

  #checkUsable(): void {
    if (this.#closedForGood) {
      throw new OrvanoRealtimeError({
        code: "sdk.realtime_closed",
        message: "This realtime client was closed.",
        hint: "Make a new client to open channels again.",
      });
    }
    if (
      this.#webSocket === undefined &&
      typeof (globalThis as { WebSocket?: unknown }).WebSocket !== "function"
    ) {
      throw new TypeError(
        "This runtime has no WebSocket; pass one with the webSocket option, such as the ws package's WebSocket.",
      );
    }
  }

  #newId(): string {
    return `s${String(this.#nextId++)}`;
  }

  #room(room: string, kind: "presence" | "broadcast"): AnyCore {
    this.#checkUsable();
    if (typeof room !== "string" || !isRoom(room)) {
      throw new TypeError(
        `${JSON.stringify(room)} is not a room: 1 to 8 segments of letters, digits, '_' or '-' joined by '.', at most 128 characters.`,
      );
    }
    const name = `${kind}.${room}`;
    const existing = this.#rooms.get(name);
    if (existing !== undefined && !existing.ended) {
      return existing;
    }
    const core =
      kind === "presence"
        ? new PresenceCore(this, this.#newId(), name)
        : new BroadcastCore(this, this.#newId(), name);
    this.#cores.set(core.id, core);
    this.#rooms.set(name, core);
    this.#opened(core);
    return core;
  }

  #activeCount(): number {
    let count = 0;
    for (const core of this.#cores.values()) {
      if (!core.ended) {
        count++;
      }
    }
    return count;
  }

  /** A new channel: subscribe it now when the connection is live, else connect. */
  #opened(core: AnyCore): void {
    this.#clearTimer("linger");
    if (this.#socket !== null && this.#phase === "live") {
      this.#subscribe(core);
    } else {
      this.#ensureConnected();
    }
  }

  #subscribe(core: AnyCore): void {
    if (core.ended || core.sentOn === this.#generation) {
      return;
    }
    const text = JSON.stringify({ type: "subscribe", ...core.subscription() });
    if (utf8Length(text) > this.#limits.maxMessageBytes) {
      core.fail(
        new OrvanoRealtimeError({
          code: "realtime.payload_too_large",
          message: `The subscribe message is larger than ${String(this.#limits.maxMessageBytes)} bytes.`,
          hint: "Use a shorter filter.",
        }),
      );
      return;
    }
    core.sentOn = this.#generation;
    this.#sendText(text);
  }

  /** Subscribes every channel the socket does not hold yet: data channels first, then rooms (AC-9). */
  #subscribeAll(): void {
    const cores = [...this.#cores.values()];
    for (const core of cores) {
      if (core.kind === "data") {
        this.#subscribe(core);
      }
    }
    for (const core of cores) {
      if (core.kind !== "data") {
        this.#subscribe(core);
      }
    }
  }

  #maybeIdle(): void {
    if (this.#activeCount() > 0 || this.#closedForGood) {
      return;
    }
    if (this.#socket !== null) {
      this.#setTimer("linger", realtimeTimings.lingerMs, () => {
        this.#goIdle();
      });
    } else if (this.#timers.has("retry") || this.#pendingOpen) {
      this.#goIdle();
    }
  }

  #goIdle(): void {
    this.#flight++;
    this.#pendingOpen = false;
    this.#clearTimer("retry");
    this.#abandon(1000, "sdk.idle");
    this.#cursor = null;
    this.#attempt = 0;
    this.#refusals = 0;
    if (!this.#disconnected && !this.#stopped) {
      this.#setStatus("idle");
    }
  }

  // ---- The connection

  #ensureConnected(): void {
    if (
      this.#closedForGood ||
      this.#disconnected ||
      this.#stopped ||
      this.#socket !== null ||
      this.#pendingOpen ||
      this.#timers.has("retry") ||
      this.#activeCount() === 0
    ) {
      return;
    }
    this.#open();
  }

  #open(): void {
    this.#clearTimer("retry");
    if (this.#activeCount() === 0) {
      this.#goIdle();
      return;
    }
    this.#listenOnline();
    const generation = ++this.#generation;
    const flight = this.#flight;
    this.#clearOutbound();
    this.#setStatus("connecting");
    if (generation !== this.#generation || flight !== this.#flight) {
      // A status listener closed or disconnected the client, or opened the socket itself.
      return;
    }
    this.#phase = "opening";

    const Ctor =
      this.#webSocket ??
      (globalThis as { WebSocket?: WebSocketConstructor }).WebSocket;
    let ws: WebSocketLike;
    try {
      if (Ctor === undefined) {
        throw new TypeError("No WebSocket.");
      }
      ws = new Ctor(realtimeUrl(this.#base, this.#project), realtimeProtocol);
    } catch {
      this.#phase = "none";
      this.#dropped(
        1006,
        sdkError(
          "sdk.connection_lost",
          "The realtime connection could not be opened.",
          null,
        ),
      );
      return;
    }
    this.#socket = ws;

    const onOpen = (): void => {
      if (this.#socket === ws) {
        // No ping runs before `ready`, so this is what notices a connection that dies in between.
        this.#setTimer("open", realtimeTimings.readyTimeoutMs, () => {
          this.#lose(
            sdkError(
              "sdk.open_timeout",
              "The realtime server did not answer the sign in within 25 seconds.",
              null,
            ),
          );
        });
        this.#phase = "authing";
        void this.#signIn(ws);
      }
    };
    const onMessage = (event: {
      readonly type: string;
      readonly data?: unknown;
    }): void => {
      if (this.#socket === ws && typeof event.data === "string") {
        this.#frame(event.data);
      }
    };
    const onClose = (event: {
      readonly type: string;
      readonly code?: unknown;
      readonly reason?: unknown;
    }): void => {
      if (this.#socket !== ws) {
        return;
      }
      const code = typeof event.code === "number" ? event.code : 1006;
      const reason = typeof event.reason === "string" ? event.reason : "";
      this.#forget();
      this.#dropped(code, null, reason);
    };
    const onError = (): void => {
      // A close event always follows.
    };
    ws.addEventListener("open", onOpen);
    ws.addEventListener("message", onMessage);
    ws.addEventListener("close", onClose);
    ws.addEventListener("error", onError);
    this.#detach = () => {
      ws.removeEventListener("open", onOpen);
      ws.removeEventListener("message", onMessage);
      ws.removeEventListener("close", onClose);
      ws.removeEventListener("error", onError);
    };
    this.#setTimer("open", realtimeTimings.openTimeoutMs, () => {
      this.#lose(
        sdkError(
          "sdk.open_timeout",
          "The realtime connection did not open within 10 seconds.",
          null,
        ),
      );
    });
  }

  async #signIn(ws: WebSocketLike): Promise<void> {
    let token: string | null;
    try {
      token = await this.#auth.token();
    } catch {
      if (this.#socket === ws) {
        this.#lose(
          sdkError(
            "sdk.connection_lost",
            "The credential for the realtime connection could not be read.",
            null,
          ),
        );
      }
      return;
    }
    if (this.#socket !== ws) {
      return;
    }
    this.#socketToken = token;
    this.#sendText(
      JSON.stringify(
        token === null ? { type: "auth" } : { type: "auth", token },
      ),
    );
  }

  /** Detaches the current socket's handlers and drops it from the client, without closing it. */
  #forget(): WebSocketLike | null {
    const ws = this.#socket;
    this.#detach?.();
    this.#detach = null;
    this.#socket = null;
    return ws;
  }

  /** The SDK gives up on the socket (a timeout): close it, and treat it as a drop at once (AC-7). */
  #lose(error: OrvanoRealtimeError): void {
    const ws = this.#forget();
    const code = error.code === "sdk.ping_timeout" ? 4000 : 1000;
    try {
      ws?.close(code, error.code);
    } catch {
      // Already closing.
    }
    this.#dropped(code === 4000 ? 4000 : 1006, error);
  }

  /** Closes the socket on purpose: no reconnect follows. */
  #abandon(code: number, reason: string): void {
    const ws = this.#forget();
    if (ws === null) {
      return;
    }
    try {
      ws.close(code, reason);
    } catch {
      // Already closing.
    }
    this.#teardown();
  }

  /** Forgets everything about the socket that was: timers, queues, the renew and resume in flight (AC-16). */
  #teardown(): void {
    for (const name of [
      "open",
      "ping",
      "pong",
      "renew",
      "stable",
      "pace",
      "notice",
    ] as const) {
      this.#clearTimer(name);
    }
    this.#phase = "none";
    this.#clearOutbound();
    this.#held = [];
    this.#renewing = false;
    this.#renewQueued = false;
    this.#renewAfterResume = null;
    this.#resumeIds.clear();
    this.#expiresAt = null;
    for (const core of this.#cores.values()) {
      core.dropped();
    }
  }

  /** The socket is gone (AC-7, AC-8): decide from the close code what comes next. */
  #dropped(code: number, sdk: OrvanoRealtimeError | null, reason = ""): void {
    const frame = this.#closeError;
    this.#closeError = null;
    this.#teardown();
    if (this.#closedForGood || this.#disconnected) {
      return;
    }

    const error =
      sdk ??
      (frame === null
        ? new OrvanoRealtimeError({
            code: looksLikeCode.test(reason) ? reason : closeCode(code),
            message:
              code === 1006 || code === 1005
                ? "The realtime connection was lost."
                : `The realtime connection closed with code ${String(code)}.`,
            closeCode: code,
          })
        : new OrvanoRealtimeError({
            code: frame.code,
            message: frame.message,
            hint: frame.hint,
            field: frame.field,
            closeCode: code,
          }));

    if (this.#activeCount() === 0) {
      this.#error = error;
      this.#goIdle();
      return;
    }

    switch (code) {
      case 4004:
        this.#stop(error, true);
        return;
      case 4001:
        void this.#refused(error);
        return;
      case 4003:
        this.#refusals++;
        if (this.#refusals > 1) {
          this.#stop(error, false);
        } else {
          this.#error = error;
          this.#open();
        }
        return;
      case 1003:
      case 1009:
        this.#notify(error);
        this.#retry(0, error);
        return;
      case 4029:
        this.#retry(realtimeTimings.rateLimitedMinMs, error);
        return;
      default:
        this.#retry(0, error);
    }
  }

  /** `4001`: ask the source for another credential, once (AC-8). */
  async #refused(error: OrvanoRealtimeError): Promise<void> {
    this.#refusals++;
    if (this.#refusals > 1) {
      this.#stop(error, false);
      return;
    }
    const refused = this.#socketToken;
    const flight = this.#flight;
    this.#pendingOpen = true;
    this.#error = error;
    this.#setStatus("reconnecting");
    let next: string | null;
    try {
      next = await this.#auth.renew(refused, error.code);
    } catch {
      if (flight === this.#flight) {
        this.#pendingOpen = false;
        // No answer is a drop, not a refusal: the next 4001 asks again.
        this.#refusals--;
        this.#retry(0, error);
      }
      return;
    }
    if (flight !== this.#flight) {
      return;
    }
    this.#pendingOpen = false;
    if (next === refused) {
      this.#stop(error, false);
      return;
    }
    this.#open();
  }

  #retry(minMs: number, error: OrvanoRealtimeError): void {
    this.#error = error;
    const ceiling = Math.min(
      realtimeTimings.backoffMaxMs,
      realtimeTimings.backoffBaseMs * 2 ** Math.min(this.#attempt, 16),
    );
    const wait = Math.max(
      minMs,
      Math.round(ceiling * (0.5 + 0.5 * this.#seams.random())),
    );
    this.#attempt++;
    // Armed first, so a status listener that disconnects, closes or connects finds it.
    this.#setTimer("retry", wait, () => {
      this.#open();
    });
    this.#setStatus("reconnecting");
  }

  #stop(error: OrvanoRealtimeError, failChannels: boolean): void {
    this.#stopped = true;
    this.#error = error;
    this.#clearTimer("retry");
    if (failChannels) {
      for (const core of [...this.#cores.values()]) {
        core.fail(error);
      }
    }
    this.#setStatus("failed");
  }

  #listenOnline(): void {
    const g = browserGlobals();
    if (
      this.#offOnline !== null ||
      typeof g.addEventListener !== "function" ||
      typeof g.removeEventListener !== "function"
    ) {
      return;
    }
    const add = g.addEventListener as (t: string, l: () => void) => void;
    const remove = g.removeEventListener as (t: string, l: () => void) => void;
    const online = (): void => {
      if (this.#timers.has("retry")) {
        this.#open();
      }
    };
    add.call(g, "online", online);
    this.#offOnline = () => {
      remove.call(g, "online", online);
    };
  }

  // ---- Frames

  #frame(text: string): void {
    this.#clearTimer("pong");
    const frame = parseFrame(text);
    if (frame === null) {
      return;
    }
    if (frame.type !== "error") {
      this.#closeError = null;
    }
    switch (frame.type) {
      case "ready":
        this.#ready(frame);
        return;
      case "subscribed": {
        const core = this.#cores.get(frame.id);
        if (
          core === undefined ||
          core.ended ||
          core.sentOn !== this.#generation
        ) {
          return;
        }
        if (
          core.kind === "data" &&
          core.owesResync &&
          !this.#resumeIds.has(core.id)
        ) {
          core.resync("sdk.not_resumed");
        }
        core.subscribed();
        if (core.kind === "presence" && core.tracked !== null) {
          this.#sendRoom(
            core,
            JSON.stringify({
              type: "presence",
              id: core.id,
              state: core.tracked,
            }),
          );
        }
        return;
      }
      case "unsubscribed": {
        const core = this.#cores.get(frame.id);
        if (core !== undefined && frame.reason !== "requested") {
          core.fail(
            new OrvanoRealtimeError({
              code: frame.reason,
              message: `The server ended the channel ${core.name}.`,
            }),
          );
        }
        return;
      }
      case "event": {
        this.#cursor = frame.cursor;
        const event: RealtimeEvent = {
          id: frame.event.id,
          type: frame.event.type,
          topic: frame.event.topic,
          occurredAt: frame.event.occurred_at,
          data: frame.event.data,
          truncated: frame.event.truncated === true,
        };
        for (const id of new Set(frame.subscriptions)) {
          const core = this.#cores.get(id);
          if (core?.kind === "data") {
            core.deliver(event);
          }
        }
        return;
      }
      case "error": {
        const error = new OrvanoRealtimeError({
          code: frame.code,
          message: frame.message,
          hint: frame.hint,
          field: frame.field,
        });
        if (frame.id === null) {
          // A close may follow and carry it; when none does, the app hears it.
          this.#closeError = error;
          this.#setTimer("notice", 0, () => {
            if (this.#closeError === error) {
              this.#notify(error);
            }
          });
          return;
        }
        const core = this.#cores.get(frame.id);
        if (core === undefined || core.ended) {
          return;
        }
        if (core.kind !== "data" && core.status === "subscribed") {
          core.report(error);
        } else {
          core.fail(error);
        }
        return;
      }
      case "pong":
        this.#cursor = frame.cursor;
        return;
      case "presence": {
        const core = this.#cores.get(frame.id);
        if (core?.kind === "presence") {
          core.apply(frame.event, frame.members);
        }
        return;
      }
      case "broadcast": {
        const core = this.#cores.get(frame.id);
        if (core?.kind === "broadcast") {
          core.deliver(frame.event, frame.payload, frame.from);
        }
        return;
      }
      case "resumed":
        this.#resumed(frame);
        return;
    }
  }

  #ready(frame: Extract<ServerFrame, { type: "ready" }>): void {
    this.#limits = frame.limits;
    if (this.#phase !== "authing") {
      // A renew's answer: never its cursor; a later expiry rearms the timer (AC-4, AC-6).
      this.#renewing = false;
      const expires =
        frame.expiresAt === null ? null : Date.parse(frame.expiresAt);
      if (
        expires !== null &&
        (this.#expiresAt === null || expires > this.#expiresAt)
      ) {
        this.#armRenew(expires);
      }
      if (this.#renewQueued) {
        this.#renewQueued = false;
        void this.#renew(false);
      }
      return;
    }

    this.#clearTimer("open");
    this.#socketUser = frame.caller.user_id;
    if (
      this.#authUser !== undefined &&
      this.#authUser !== frame.caller.user_id
    ) {
      // The source changed while this socket signed in.
      this.#identityChanged();
      return;
    }
    this.#armRenew(
      frame.expiresAt === null ? null : Date.parse(frame.expiresAt),
    );
    this.#armPing();
    this.#setTimer("stable", realtimeTimings.stableMs, () => {
      this.#attempt = 0;
      this.#refusals = 0;
    });

    const held = this.#cursor;
    if (held === null) {
      this.#cursor = frame.cursor;
    }

    const owing: DataCore[] = [];
    for (const core of this.#cores.values()) {
      if (core.kind === "data" && !core.ended && core.owesResync) {
        owing.push(core);
      }
    }
    if (held !== null && owing.length > 0) {
      const entries = owing.slice(0, this.#limits.maxSubscriptions);
      const text = JSON.stringify({
        type: "resume",
        cursor: held,
        subscriptions: entries.map((core) => core.subscription()),
      });
      if (utf8Length(text) <= this.#limits.maxMessageBytes) {
        this.#phase = "resuming";
        for (const core of entries) {
          core.sentOn = this.#generation;
          this.#resumeIds.add(core.id);
        }
        this.#sendText(text);
        return;
      }
    }
    this.#goLive();
  }

  #resumed(frame: Extract<ServerFrame, { type: "resumed" }>): void {
    if (this.#phase !== "resuming") {
      return;
    }
    this.#cursor = frame.cursor;
    for (const id of this.#resumeIds) {
      const core = this.#cores.get(id);
      if (core?.kind !== "data" || core.ended) {
        continue;
      }
      if (frame.complete) {
        core.owesResync = false;
      } else {
        core.resync(frame.reason ?? "realtime.resume_unavailable");
      }
    }
    this.#resumeIds.clear();
    const held = this.#held;
    this.#held = [];
    for (const text of held) {
      this.#sendText(text);
    }
    this.#goLive();
    const renew = this.#renewAfterResume;
    if (renew !== null) {
      this.#renewAfterResume = null;
      void this.#renew(renew);
    }
  }

  #goLive(): void {
    this.#phase = "live";
    this.#error = null;
    this.#setStatus("connected");
    this.#subscribeAll();
  }

  // ---- Pings and renewal

  #armPing(): void {
    const wait =
      realtimeTimings.pingMs +
      Math.round(this.#seams.random() * realtimeTimings.pingJitterMs);
    this.#setTimer("ping", wait, () => {
      if (this.#socket === null) {
        return;
      }
      this.#pingWaits = true;
      this.#pump();
      this.#armPing();
    });
  }

  /** Gives the server 25 seconds to send anything after a ping (AC-5). */
  #armPong(): void {
    if (this.#timers.has("pong")) {
      return;
    }
    this.#setTimer("pong", realtimeTimings.pongTimeoutMs, () => {
      this.#lose(
        sdkError(
          "sdk.ping_timeout",
          "The realtime server stopped answering.",
          4000,
        ),
      );
    });
  }

  #armRenew(expiresAt: number | null): void {
    this.#clearTimer("renew");
    this.#expiresAt = expiresAt;
    if (expiresAt === null || Number.isNaN(expiresAt)) {
      this.#expiresAt = null;
      return;
    }
    const wait = Math.max(
      realtimeTimings.renewMinMs,
      expiresAt - realtimeTimings.renewMarginMs - this.#seams.now(),
    );
    this.#setTimer("renew", wait, () => {
      void this.#renew(true);
    });
  }

  /** Sends a new `auth` on the open socket (AC-6): `forced` refreshes unless the source holds a newer token. */
  async #renew(forced: boolean): Promise<void> {
    const ws = this.#socket;
    if (ws === null || (this.#phase !== "live" && this.#phase !== "resuming")) {
      return;
    }
    if (this.#phase === "resuming") {
      this.#renewAfterResume = forced || this.#renewAfterResume === true;
      return;
    }
    if (this.#renewing) {
      this.#renewQueued = true;
      return;
    }
    this.#renewing = true;
    let token: string | null;
    try {
      token = forced
        ? await this.#auth.renew(this.#socketToken, "sdk.renew")
        : await this.#auth.token();
    } catch {
      // The source could not refresh now; the server's 4001 at expiry asks again.
      if (this.#socket === ws) {
        this.#renewing = false;
      }
      return;
    }
    if (this.#socket !== ws) {
      return;
    }
    if (token === null || token === this.#socketToken) {
      this.#renewing = false;
      return;
    }
    this.#socketToken = token;
    this.#sendText(JSON.stringify({ type: "auth", token }));
  }

  #authChanged(change: RealtimeAuthChange): void {
    if (this.#closedForGood) {
      return;
    }
    this.#authUser = change.userId;
    if (this.#socketUser === undefined) {
      // No socket was ever ready: the next `auth` asks the source, and its `ready` is compared then.
      if (change.kind !== "updated") {
        this.#restart();
      }
      return;
    }
    const sameCaller =
      (change.kind === "refreshed" || change.kind === "updated") &&
      change.userId === this.#socketUser;
    if (!sameCaller) {
      this.#identityChanged();
      return;
    }
    if (change.kind !== "refreshed") {
      return;
    }
    this.#restart();
    if (
      this.#socket !== null &&
      (this.#phase === "live" || this.#phase === "resuming")
    ) {
      void this.#renew(false);
    }
  }

  /** A stopped client tries again with a new credential (AC-8). */
  #restart(): void {
    if (this.#stopped && !this.#disconnected && this.#activeCount() > 0) {
      this.connect();
    }
  }

  /** Another caller (AC-6): reconnect at once with it, with no cursor; channels the old one could not have retry. */
  #identityChanged(): void {
    this.#flight++;
    this.#pendingOpen = false;
    this.#cursor = null;
    this.#socketUser = this.#authUser;
    for (const core of this.#cores.values()) {
      core.revive();
    }
    this.#stopped = false;
    this.#refusals = 0;
    this.#attempt = 0;
    this.#abandon(1000, "sdk.identity_changed");
    this.#clearTimer("retry");
    if (this.#disconnected) {
      return;
    }
    if (this.#activeCount() > 0) {
      this.#open();
    }
  }

  // ---- Sending, status and timers

  /** What may go per window: `max_messages_per_window` minus a reserve, which pings may use (AC-14). */
  #budget(): number {
    return Math.max(
      1,
      this.#limits.maxMessagesPerWindow - realtimeTimings.pacingReserve,
    );
  }

  /** Sends one of the client's own frames, in order and before every waiting room message. */
  #sendText(text: string): void {
    this.#ownFrames.push(text);
    this.#pump();
  }

  /**
   * Sends a room message, or lets it wait. A presence room keeps only its newest waiting state; a broadcast answers
   * `false`, sending nothing, once a whole window of room messages waits (AC-14).
   */
  #sendRoom(core: AnyCore, text: string): boolean {
    const frame: RoomFrame = { core, text };
    if (core.kind === "presence") {
      const waiting = this.#roomFrames.findIndex((f) => f.core === core);
      if (waiting >= 0) {
        this.#roomFrames[waiting] = frame;
        return true;
      }
    } else if (this.#roomFrames.length >= this.#budget()) {
      return false;
    }
    this.#roomFrames.push(frame);
    this.#pump();
    return true;
  }

  #clearOutbound(): void {
    this.#pingWaits = false;
    this.#ownFrames = [];
    this.#roomFrames = [];
    this.#sentAt = [];
  }

  #pump(): void {
    const ws = this.#socket;
    if (ws === null) {
      return;
    }
    const windowMs = this.#limits.windowSeconds * 1000;
    const budget = this.#budget();
    const now = this.#seams.now();
    while ((this.#sentAt[0] ?? Infinity) <= now - windowMs) {
      this.#sentAt.shift();
    }
    const send = (text: string): void => {
      this.#sentAt.push(now);
      try {
        ws.send(text);
      } catch {
        // The socket is closing; its close event follows.
      }
    };
    if (
      this.#pingWaits &&
      this.#sentAt.length < Math.max(budget, this.#limits.maxMessagesPerWindow)
    ) {
      this.#pingWaits = false;
      // Armed before the ping goes, so an answer that comes at once clears it.
      this.#armPong();
      send(JSON.stringify({ type: "ping" }));
    }
    while (this.#sentAt.length < budget) {
      const text = this.#ownFrames.shift() ?? this.#roomFrames.shift()?.text;
      if (text === undefined) {
        break;
      }
      send(text);
    }
    const oldest = this.#sentAt[0];
    if (
      (this.#pingWaits ||
        this.#ownFrames.length > 0 ||
        this.#roomFrames.length > 0) &&
      oldest !== undefined &&
      !this.#timers.has("pace")
    ) {
      this.#setTimer("pace", Math.max(0, oldest + windowMs - now), () => {
        this.#pump();
      });
    }
  }

  #setStatus(status: RealtimeStatus): void {
    if (this.#status === status) {
      return;
    }
    this.#status = status;
    this.#emit("status", status);
  }

  #notify(error: OrvanoRealtimeError): void {
    this.#emit("error", error);
  }

  #emit(type: string, value: unknown): void {
    const set = this.#listeners.get(type);
    if (set === undefined) {
      return;
    }
    for (const fn of [...set]) {
      try {
        (fn as (value: unknown) => void)(value);
      } catch (error) {
        queueMicrotask(() => {
          throw error;
        });
      }
    }
  }

  #setTimer(name: TimerName, ms: number, fn: () => void): void {
    this.#clearTimer(name);
    const handle = this.#seams.setTimeout(() => {
      if (this.#timers.get(name) === handle) {
        this.#timers.delete(name);
        fn();
      }
    }, ms);
    this.#timers.set(name, handle);
  }

  #clearTimer(name: TimerName): void {
    const handle = this.#timers.get(name);
    if (handle !== undefined) {
      this.#timers.delete(name);
      this.#seams.clearTimeout(handle);
    }
  }
}
