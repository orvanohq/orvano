// Realtime channels (spec 0048, AC-2, AC-3, AC-11 to AC-13): data channels, presence rooms and broadcast rooms. The
// realtime client drives one core per server subscription; the app holds handles on a core, each with its own
// listeners and, for data and broadcast, async iterators.

import { OrvanoRealtimeError } from "./errors.ts";
import {
  isBroadcastEvent,
  utf8Length,
  type RawCaller,
  type RealtimeLimits,
} from "./protocol.ts";

/** Where a channel is: waiting, subscribed, failed for good, or closed by the app. */
export type ChannelStatus = "pending" | "subscribed" | "failed" | "closed";

/** One event of a data channel, as the server sent it. */
export type RealtimeEvent = {
  /** The event's `evt_` ID; the SDK delivers each ID once. */
  readonly id: string;
  /** Such as `db.row.created`. */
  readonly type: string;
  /** Such as `db.default.messages.created`. */
  readonly topic: string;
  /** When it happened, an RFC 3339 UTC time. */
  readonly occurredAt: string;
  /** The payload: for a row event `{ table, row }` (and `changed` on an update). */
  readonly data: unknown;
  /** True when the server sent only the row's `id` because the event was too large. */
  readonly truncated: boolean;
};

/** What a data channel's iterator yields. */
export type RealtimeMessage =
  | { readonly type: "event"; readonly event: RealtimeEvent }
  | { readonly type: "resync"; readonly reason: string };

/** A filter of `db.{database}.{table}`: 1 to 8 columns that must all equal their value. */
export type ChannelFilter = Readonly<
  Record<string, string | number | boolean | null>
>;

/** Who did something in a room. */
export type RealtimeCaller = {
  /** `user`, `guest`, `api_key` or `agent`. */
  readonly type: string;
  readonly userId: string | null;
};

/** One member of a presence room. */
export type PresenceMember = {
  /** Opaque, new on each join, stable through updates. */
  readonly key: string;
  readonly caller: RealtimeCaller;
  readonly state: unknown;
  /** True for this connection's own entry. */
  readonly self: boolean;
};

/** A change of a presence room. */
export type PresenceChange = {
  readonly event: "sync" | "join" | "update" | "leave";
  /** The member that joined, updated or left; `null` for `sync`. */
  readonly member: PresenceMember | null;
  /** Every member after the change. */
  readonly members: readonly PresenceMember[];
};

/** One broadcast another connection sent to the room. */
export type BroadcastMessage = {
  readonly event: string;
  readonly payload: unknown;
  readonly from: RealtimeCaller;
};

type Unsubscribe = () => void;

/** What every channel has. */
interface ChannelBase {
  /** The subscription ID the SDK gave it, such as `s3`. */
  readonly id: string;
  /** The channel name, such as `db.default.messages` or `presence.doc.42`. */
  readonly name: string;
  readonly status: ChannelStatus;
  /** Why the channel failed, or `null`. */
  readonly error: OrvanoRealtimeError | null;
  on(type: "status", fn: (status: ChannelStatus) => void): Unsubscribe;
  /** Fatal errors (the channel failed) and, on rooms, refused messages (the channel stays). */
  on(type: "error", fn: (error: OrvanoRealtimeError) => void): Unsubscribe;
  /** Unsubscribes and ends the channel. Safe to call twice. */
  close(): void;
}

/** A data channel: `db.{database}.{table}`, `db.{database}.{table}.{row_id}`, `storage.{bucket}` or `account`. */
export interface RealtimeChannel
  extends ChannelBase, AsyncIterable<RealtimeMessage> {
  readonly filter: ChannelFilter | null;
  on(type: "event", fn: (event: RealtimeEvent) => void): Unsubscribe;
  /** The channel may have missed events: fetch what it shows again. `reason` says why. */
  on(type: "resync", fn: (reason: string) => void): Unsubscribe;
  on(type: "status", fn: (status: ChannelStatus) => void): Unsubscribe;
  on(type: "error", fn: (error: OrvanoRealtimeError) => void): Unsubscribe;
}

/** A presence room, `presence.{room}`. */
export interface PresenceChannel extends ChannelBase {
  /** The room's members as this connection last heard. */
  readonly members: readonly PresenceMember[];
  on(type: "change", fn: (change: PresenceChange) => void): Unsubscribe;
  on(type: "status", fn: (status: ChannelStatus) => void): Unsubscribe;
  on(type: "error", fn: (error: OrvanoRealtimeError) => void): Unsubscribe;
  /** Joins the room with `state` (a JSON object), or updates it; sent again after every reconnect. */
  track(state: Readonly<Record<string, unknown>>): void;
  /** Leaves the room; the channel stays subscribed. */
  untrack(): void;
  /** The members with a user, grouped by user ID (one user may have several devices). */
  byUser(): ReadonlyMap<string, readonly PresenceMember[]>;
}

/** A broadcast room, `broadcast.{room}`. */
export interface BroadcastChannel
  extends ChannelBase, AsyncIterable<BroadcastMessage> {
  on(type: "message", fn: (message: BroadcastMessage) => void): Unsubscribe;
  on(type: "status", fn: (status: ChannelStatus) => void): Unsubscribe;
  on(type: "error", fn: (error: OrvanoRealtimeError) => void): Unsubscribe;
  /**
   * Sends `event` with `payload` to everyone else in the room. Answers `false`, sending nothing, when the channel is
   * not subscribed right now (a broadcast never waits for a connection), or when a whole window of room messages (90
   * by default) already waits to go out.
   */
  send(event: string, payload?: unknown): boolean;
}

/** What a channel core needs from its realtime client. */
export interface ChannelHost {
  /** The channel's last handle closed: unsubscribe it when the server knows it. */
  closed(core: AnyCore): void;
  /**
   * Takes a room frame to send, when the room is subscribed on a live connection and not too much waits already;
   * answers whether it did.
   */
  sendRoomFrame(core: AnyCore, frame: Record<string, unknown>): boolean;
  /** The limits of the current connection, or the defaults. */
  limits(): RealtimeLimits;
}

/** The most unread messages an iterator holds. */
export const iteratorCapacity = 1_000;

/** The most event IDs a data channel remembers (AC-11). */
export const seenCapacity = 1_000;

/** A listener map; a listener that throws never stops the others, and its error still surfaces. */
class Emitter {
  readonly #listeners = new Map<string, Set<(value: never) => void>>();

  on(type: string, fn: (value: never) => void): Unsubscribe {
    let set = this.#listeners.get(type);
    if (set === undefined) {
      set = new Set();
      this.#listeners.set(type, set);
    }
    // A wrapper, so one function added twice is two listeners and each removal removes one.
    const entry = (value: never): void => {
      fn(value);
    };
    set.add(entry);
    return () => {
      set.delete(entry);
    };
  }

  emit(type: string, value: unknown): void {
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
}

/** One iterator's buffer. */
class Queue<T> implements AsyncIterator<T> {
  readonly #items: T[] = [];
  /** The `next()` calls that wait for a message, oldest first. */
  readonly #waiting: {
    readonly resolve: (result: IteratorResult<T>) => void;
    readonly reject: (error: unknown) => void;
  }[] = [];
  #error: OrvanoRealtimeError | null = null;
  #done = false;
  readonly #onReturn: () => void;
  readonly #onOverflow: (items: T[]) => void;
  /** Called once when the queue takes nothing more (ended, failed or returned). */
  onFinish: () => void = () => undefined;

  constructor(onReturn: () => void, onOverflow: (items: T[]) => void) {
    this.#onReturn = onReturn;
    this.#onOverflow = onOverflow;
  }

  get open(): boolean {
    return !this.#done && this.#error === null;
  }

  push(item: T): void {
    if (!this.open) {
      return;
    }
    const waiting = this.#waiting.shift();
    if (waiting !== undefined) {
      waiting.resolve({ value: item, done: false });
      return;
    }
    this.#items.push(item);
    if (this.#items.length > iteratorCapacity) {
      this.#onOverflow(this.#items);
    }
  }

  fail(error: OrvanoRealtimeError): void {
    if (!this.open) {
      return;
    }
    this.#error = error;
    this.onFinish();
    // A waiting `next()` has nothing buffered, so it throws now; otherwise the buffer drains first.
    const waiting = this.#waiting.shift();
    if (waiting !== undefined) {
      waiting.reject(error);
      this.end();
    }
  }

  end(): void {
    if (this.#done) {
      return;
    }
    const wasOpen = this.#error === null;
    this.#done = true;
    if (wasOpen) {
      this.onFinish();
    }
    for (const waiting of this.#waiting.splice(0)) {
      waiting.resolve({ value: undefined, done: true });
    }
  }

  next(): Promise<IteratorResult<T>> {
    if (this.#items.length > 0) {
      return Promise.resolve({ value: this.#items.shift() as T, done: false });
    }
    if (this.#error !== null && !this.#done) {
      this.#done = true;
      return Promise.reject(this.#error);
    }
    if (this.#done) {
      return Promise.resolve({ value: undefined, done: true });
    }
    return new Promise((resolve, reject) => {
      this.#waiting.push({ resolve, reject });
    });
  }

  return(): Promise<IteratorResult<T>> {
    this.#items.length = 0;
    this.#error = null;
    this.end();
    this.#onReturn();
    return Promise.resolve({ value: undefined, done: true });
  }
}

function toCaller(raw: RawCaller): RealtimeCaller {
  return { type: raw.type, userId: raw.user_id };
}

function isPlainObject(value: unknown): value is Record<string, unknown> {
  if (typeof value !== "object" || value === null || Array.isArray(value)) {
    return false;
  }
  const proto: unknown = Object.getPrototypeOf(value);
  return proto === Object.prototype || proto === null;
}

function tooLarge(what: string, limit: number): OrvanoRealtimeError {
  return new OrvanoRealtimeError({
    code: "realtime.payload_too_large",
    message: `The ${what} is larger than ${String(limit)} bytes, the most the server takes.`,
    hint: "Send less data, or keep large data in a table and send its ID.",
  });
}

/** Checks a frame's size against `max_message_bytes` (AC-14). */
export function checkFrame(text: string, limits: RealtimeLimits): void {
  if (utf8Length(text) > limits.maxMessageBytes) {
    throw tooLarge("message", limits.maxMessageBytes);
  }
}

/** Codes a new caller may no longer get: the channel tries again after an identity change (AC-6). */
const callerCodes: ReadonlySet<string> = new Set([
  "realtime.channel_forbidden",
  "realtime.channel_not_found",
]);

/**
 * One server subscription: the state the realtime client drives. The app holds handles on it (one for a data
 * channel, any number for a room, AC-2); the last handle's `close()` closes it.
 */
export abstract class ChannelCore {
  readonly id: string;
  readonly name: string;
  abstract readonly kind: "data" | "presence" | "broadcast";
  /** The socket generation its `subscribe` (or `resume` entry) went out on, or `-1`. */
  sentOn = -1;
  /** Set when a drop finds it subscribed: it owes a `resync` until a complete resume or a `resync` pays it (AC-10). */
  owesResync = false;
  /** The open handles. */
  refs = 0;
  protected readonly host: ChannelHost;
  readonly #emitter = new Emitter();
  #status: ChannelStatus = "pending";
  #error: OrvanoRealtimeError | null = null;

  constructor(host: ChannelHost, id: string, name: string) {
    this.host = host;
    this.id = id;
    this.name = name;
  }

  get status(): ChannelStatus {
    return this.#status;
  }

  get error(): OrvanoRealtimeError | null {
    return this.#error;
  }

  /** Whether the channel is done (failed or closed). */
  get ended(): boolean {
    return this.#status === "failed" || this.#status === "closed";
  }

  on(type: string, fn: (value: never) => void): Unsubscribe {
    return this.#emitter.on(type, fn);
  }

  protected emit(type: string, value: unknown): void {
    this.#emitter.emit(type, value);
  }

  /** A handle closed; the last one closes the channel. */
  release(): void {
    this.refs = Math.max(0, this.refs - 1);
    if (this.refs === 0) {
      this.close();
    }
  }

  /** Closes the channel for every handle and tells the host. */
  close(): void {
    if (this.#status === "closed") {
      return;
    }
    this.#status = "closed";
    this.emit("status", "closed");
    this.emit("_end", undefined);
    this.host.closed(this as unknown as AnyCore);
  }

  /** The `subscribe` message (and `resume` entry) of this channel. */
  subscription(): { id: string; channel: string; filter?: ChannelFilter } {
    return { id: this.id, channel: this.name };
  }

  protected setStatus(status: ChannelStatus): void {
    if (this.#status === status || this.ended) {
      return;
    }
    this.#status = status;
    this.emit("status", status);
  }

  /** The server answered `subscribed`. */
  subscribed(): void {
    this.setStatus("subscribed");
  }

  /** The connection dropped: back to `pending` until it subscribes again. */
  dropped(): void {
    if (this.ended) {
      return;
    }
    this.owesResync = this.owesResync || this.#status === "subscribed";
    this.sentOn = -1;
    this.setStatus("pending");
  }

  /** The channel failed for good. */
  fail(error: OrvanoRealtimeError): void {
    if (this.ended) {
      return;
    }
    this.#error = error;
    this.sentOn = -1;
    this.setStatus("failed");
    this.emit("error", error);
    this.emit("_fail", error);
  }

  /** A refused room message: the channel stays (AC-12). */
  report(error: OrvanoRealtimeError): void {
    if (!this.ended) {
      this.emit("error", error);
    }
  }

  /** After an identity change, a channel the old caller could not have goes back to `pending` (AC-6). */
  revive(): boolean {
    if (
      this.#status !== "failed" ||
      this.#error === null ||
      !callerCodes.has(this.#error.code)
    ) {
      return false;
    }
    this.#error = null;
    this.#status = "pending";
    this.emit("status", "pending");
    return true;
  }
}

/** A data channel's subscription. */
export class DataCore extends ChannelCore {
  readonly kind = "data";
  readonly filter: ChannelFilter | null;
  readonly #seen = new Set<string>();
  readonly #order: string[] = [];

  constructor(
    host: ChannelHost,
    id: string,
    name: string,
    filter: ChannelFilter | null,
  ) {
    super(host, id, name);
    this.filter = filter;
  }

  override subscription(): {
    id: string;
    channel: string;
    filter?: ChannelFilter;
  } {
    return this.filter === null
      ? { id: this.id, channel: this.name }
      : { id: this.id, channel: this.name, filter: this.filter };
  }

  /** Delivers `event` unless this channel already did (AC-11). */
  deliver(event: RealtimeEvent): void {
    if (this.ended || this.#seen.has(event.id)) {
      return;
    }
    this.#seen.add(event.id);
    this.#order.push(event.id);
    if (this.#order.length > seenCapacity) {
      const oldest = this.#order.shift();
      if (oldest !== undefined) {
        this.#seen.delete(oldest);
      }
    }
    this.emit("event", event);
  }

  /** Tells the app to fetch again, and pays the debt (AC-10). */
  resync(reason: string): void {
    this.owesResync = false;
    if (!this.ended) {
      this.emit("resync", reason);
    }
  }
}

/** A presence room's subscription, shared by its handles. */
export class PresenceCore extends ChannelCore {
  readonly kind = "presence";
  #members = new Map<string, PresenceMember>();
  /** The state to track, kept across reconnects, or `null`. */
  tracked: Readonly<Record<string, unknown>> | null = null;

  get members(): readonly PresenceMember[] {
    return [...this.#members.values()];
  }

  track(state: Readonly<Record<string, unknown>>): void {
    if (!isPlainObject(state)) {
      throw new TypeError("A presence state must be a plain JSON object.");
    }
    const limits = this.host.limits();
    if (utf8Length(JSON.stringify(state)) > limits.maxPresenceStateBytes) {
      throw tooLarge("presence state", limits.maxPresenceStateBytes);
    }
    if (this.ended) {
      return;
    }
    this.tracked = state;
    this.host.sendRoomFrame(this, { type: "presence", id: this.id, state });
  }

  untrack(): void {
    if (this.tracked === null || this.ended) {
      return;
    }
    this.tracked = null;
    this.host.sendRoomFrame(this, {
      type: "presence",
      id: this.id,
      state: null,
    });
  }

  byUser(): ReadonlyMap<string, readonly PresenceMember[]> {
    const groups = new Map<string, PresenceMember[]>();
    for (const member of this.#members.values()) {
      const user = member.caller.userId;
      if (user === null) {
        continue;
      }
      const list = groups.get(user);
      if (list === undefined) {
        groups.set(user, [member]);
      } else {
        list.push(member);
      }
    }
    return groups;
  }

  /** A `presence` frame of this room. */
  apply(
    event: string,
    raw: readonly {
      key: string;
      caller: RawCaller;
      state: unknown;
      self?: boolean | null;
    }[],
  ): void {
    if (this.ended) {
      return;
    }
    const members = raw.map((m): PresenceMember => ({
      key: m.key,
      caller: toCaller(m.caller),
      state: m.state,
      self: m.self === true,
    }));
    let member: PresenceMember | null = null;
    switch (event) {
      case "sync":
        this.#members = new Map(members.map((m) => [m.key, m]));
        break;
      case "join":
      case "update":
        member = members[0] ?? null;
        if (member !== null) {
          this.#members.set(member.key, member);
        }
        break;
      case "leave":
        member = members[0] ?? null;
        if (member !== null) {
          this.#members.delete(member.key);
        }
        break;
      default:
        return;
    }
    const change: PresenceChange = {
      event,
      member,
      members: this.members,
    };
    this.emit("change", change);
  }

  override dropped(): void {
    super.dropped();
    // Nobody is known to be here while the connection is down; a fresh sync follows the reconnect (AC-12).
    if (this.#members.size > 0 && !this.ended) {
      this.#members.clear();
      const change: PresenceChange = {
        event: "sync",
        member: null,
        members: [],
      };
      this.emit("change", change);
    }
  }
}

/** A broadcast room's subscription, shared by its handles. */
export class BroadcastCore extends ChannelCore {
  readonly kind = "broadcast";

  send(event: string, payload: unknown): boolean {
    if (typeof event !== "string" || !isBroadcastEvent(event)) {
      throw new TypeError(
        "A broadcast event is 1 to 64 letters, digits, '_', '.', ':' or '-'.",
      );
    }
    const limits = this.host.limits();
    if (
      utf8Length(JSON.stringify(payload ?? null)) > limits.maxBroadcastBytes
    ) {
      throw tooLarge("broadcast payload", limits.maxBroadcastBytes);
    }
    return this.host.sendRoomFrame(this, {
      type: "broadcast",
      id: this.id,
      event,
      payload: payload ?? null,
    });
  }

  deliver(event: string, payload: unknown, from: RawCaller): void {
    if (this.ended) {
      return;
    }
    const message: BroadcastMessage = { event, payload, from: toCaller(from) };
    this.emit("message", message);
  }
}

/** Any channel core the realtime client keeps. */
export type AnyCore = DataCore | PresenceCore | BroadcastCore;

/** What one app handle holds: its listeners and iterators, all removed when it closes. */
abstract class Handle<C extends ChannelCore> {
  protected readonly core: C;
  readonly #unsubscribes = new Set<Unsubscribe>();
  readonly #queues = new Set<Queue<unknown>>();
  #closed = false;

  constructor(core: C) {
    this.core = core;
    core.refs++;
  }

  get id(): string {
    return this.core.id;
  }

  get name(): string {
    return this.core.name;
  }

  get status(): ChannelStatus {
    return this.#closed ? "closed" : this.core.status;
  }

  get error(): OrvanoRealtimeError | null {
    return this.core.error;
  }

  protected get closed(): boolean {
    return this.#closed;
  }

  on(type: string, fn: (value: never) => void): Unsubscribe {
    if (typeof fn !== "function") {
      throw new TypeError("A listener must be a function.");
    }
    if (this.#closed) {
      return () => undefined;
    }
    const off = this.core.on(type, fn);
    this.#unsubscribes.add(off);
    return () => {
      off();
      this.#unsubscribes.delete(off);
    };
  }

  close(): void {
    if (this.#closed) {
      return;
    }
    this.#closed = true;
    // Release first, so this handle's status listeners still hear `closed` when it was the last one.
    this.core.release();
    for (const off of this.#unsubscribes) {
      off();
    }
    this.#unsubscribes.clear();
    for (const queue of this.#queues) {
      queue.end();
    }
    this.#queues.clear();
  }

  /** An iterator fed by `wire`, ended by the handle or channel closing and failed by the channel failing (AC-3). */
  protected iterate<T>(
    wire: (push: (item: T) => void) => Unsubscribe[],
    onOverflow: (items: T[]) => void,
  ): AsyncIterator<T> {
    const queue: Queue<T> = new Queue(() => {
      this.close();
    }, onOverflow);
    if (this.#closed || this.core.status === "closed") {
      queue.end();
      return queue;
    }
    if (this.core.error !== null) {
      queue.fail(this.core.error);
      return queue;
    }
    const offs = [
      ...wire((item) => {
        queue.push(item);
      }),
      this.core.on("_fail", (error: OrvanoRealtimeError) => {
        queue.fail(error);
      }),
      this.core.on("_end", () => {
        queue.end();
      }),
    ];
    this.#queues.add(queue as Queue<unknown>);
    queue.onFinish = () => {
      for (const off of offs) {
        off();
      }
      this.#queues.delete(queue as Queue<unknown>);
    };
    return queue;
  }
}

/** The app's handle on a data channel. */
export class DataHandle extends Handle<DataCore> implements RealtimeChannel {
  get filter(): ChannelFilter | null {
    return this.core.filter;
  }

  [Symbol.asyncIterator](): AsyncIterator<RealtimeMessage> {
    return this.iterate<RealtimeMessage>(
      (push) => [
        this.core.on("event", (event: RealtimeEvent) => {
          push({ type: "event", event });
        }),
        this.core.on("resync", (reason: string) => {
          push({ type: "resync", reason });
        }),
      ],
      (items) => {
        // Too far behind: what it holds is useless, so it fetches again.
        items.length = 0;
        items.push({ type: "resync", reason: "sdk.buffer_overflow" });
      },
    );
  }
}

/** The app's handle on a presence room. */
export class PresenceHandle
  extends Handle<PresenceCore>
  implements PresenceChannel
{
  get members(): readonly PresenceMember[] {
    return this.closed ? [] : this.core.members;
  }

  track(state: Readonly<Record<string, unknown>>): void {
    if (!this.closed) {
      this.core.track(state);
    }
  }

  untrack(): void {
    if (!this.closed) {
      this.core.untrack();
    }
  }

  byUser(): ReadonlyMap<string, readonly PresenceMember[]> {
    return this.closed ? new Map() : this.core.byUser();
  }
}

/** The app's handle on a broadcast room. */
export class BroadcastHandle
  extends Handle<BroadcastCore>
  implements BroadcastChannel
{
  send(event: string, payload?: unknown): boolean {
    if (this.closed) {
      if (typeof event !== "string" || !isBroadcastEvent(event)) {
        throw new TypeError(
          "A broadcast event is 1 to 64 letters, digits, '_', '.', ':' or '-'.",
        );
      }
      return false;
    }
    return this.core.send(event, payload);
  }

  [Symbol.asyncIterator](): AsyncIterator<BroadcastMessage> {
    return this.iterate<BroadcastMessage>(
      (push) => [this.core.on("message", push)],
      (items) => {
        // Broadcasts are signals of the moment: keep the newest.
        items.shift();
      },
    );
  }
}
