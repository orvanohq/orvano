// The realtime protocol as the SDK speaks it (spec 0048): `contract/realtime.yaml` written by hand, the grammar of
// channel names and the frames the server sends. A test compares the lists here with the contract (AC-19).

/** The WebSocket subprotocol. */
export const realtimeProtocol = "orvano.v1";

/** Every client message type the SDK sends. */
export const clientMessageTypes = [
  "auth",
  "subscribe",
  "unsubscribe",
  "ping",
  "presence",
  "broadcast",
  "resume",
] as const;

/** Every server message type the SDK reads. */
export const serverMessageTypes = [
  "ready",
  "subscribed",
  "unsubscribed",
  "event",
  "error",
  "pong",
  "presence",
  "broadcast",
  "resumed",
] as const;

/** Every close code of the contract, each handled by the SDK (spec 0048, *Close codes as the SDK applies them*). */
export const contractCloseCodes = [
  1001, 1003, 1009, 4001, 4003, 4004, 4008, 4011, 4029,
] as const;

/** The limits before the first `ready` (the server's defaults). */
export const defaultLimits: RealtimeLimits = {
  maxSubscriptions: 100,
  maxMessageBytes: 16_384,
  maxMessagesPerWindow: 100,
  windowSeconds: 10,
  maxPresenceStateBytes: 1_024,
  maxBroadcastBytes: 8_192,
};

/** The limits the SDK checks before sending, and its pacing (AC-14). */
export type RealtimeLimits = {
  readonly maxSubscriptions: number;
  readonly maxMessageBytes: number;
  readonly maxMessagesPerWindow: number;
  readonly windowSeconds: number;
  readonly maxPresenceStateBytes: number;
  readonly maxBroadcastBytes: number;
};

// Spec 0094: a db channel names its database first (`default` for the project's own).
const tableName = "[a-z][a-z0-9_]{0,31}\\.[a-z][a-z0-9_]{0,62}";
const dataChannels: readonly RegExp[] = [
  new RegExp(`^db\\.${tableName}$`),
  new RegExp(
    `^db\\.${tableName}\\.[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$`,
  ),
  /^storage\.[a-z0-9][a-z0-9_-]{0,62}$/,
  /^account$/,
];
const tableChannel = new RegExp(`^db\\.${tableName}$`);
const roomName = /^[A-Za-z0-9_-]{1,64}(\.[A-Za-z0-9_-]{1,64}){0,7}$/;
const eventName = /^[A-Za-z0-9_.:-]{1,64}$/;

/** Whether `name` is a data channel: `db.{database}.{table}`, `db.{database}.{table}.{row_id}`, `storage.{bucket}` or `account`. */
export function isDataChannel(name: string): boolean {
  return dataChannels.some((pattern) => pattern.test(name));
}

/** Whether `name` is `db.{database}.{table}`, the one channel that takes a filter. */
export function takesFilter(name: string): boolean {
  return tableChannel.test(name);
}

/** Whether `room` is a room name: 1 to 8 segments joined by `.`, at most 128 characters. */
export function isRoom(room: string): boolean {
  return room.length <= 128 && roomName.test(room);
}

/** Whether `event` is a broadcast event name. */
export function isBroadcastEvent(event: string): boolean {
  return eventName.test(event);
}

/** The UTF-8 length of `text`, as the server counts a frame. */
export function utf8Length(text: string): number {
  let bytes = 0;
  for (let i = 0; i < text.length; i++) {
    const code = text.charCodeAt(i);
    if (code < 0x80) {
      bytes += 1;
    } else if (code < 0x800) {
      bytes += 2;
    } else if (code >= 0xd800 && code <= 0xdbff && i + 1 < text.length) {
      // A surrogate pair is one four byte character.
      bytes += 4;
      i++;
    } else {
      bytes += 3;
    }
  }
  return bytes;
}

/** A caller as the server names it in `ready`, presence members and broadcasts. */
export type RawCaller = {
  readonly type: string;
  readonly user_id: string | null;
};

/** One server frame, as parsed. Fields the SDK does not read are left out. */
export type ServerFrame =
  | {
      readonly type: "ready";
      readonly caller: RawCaller;
      readonly expiresAt: string | null;
      readonly limits: RealtimeLimits;
      readonly cursor: string;
    }
  | { readonly type: "subscribed"; readonly id: string }
  | {
      readonly type: "unsubscribed";
      readonly id: string;
      readonly reason: string;
    }
  | {
      readonly type: "event";
      readonly subscriptions: readonly string[];
      readonly event: {
        readonly id: string;
        readonly type: string;
        readonly topic: string;
        readonly occurred_at: string;
        readonly data: unknown;
        readonly truncated?: boolean | null;
      };
      readonly cursor: string;
    }
  | {
      readonly type: "error";
      readonly code: string;
      readonly message: string;
      readonly hint: string | null;
      readonly id: string | null;
      readonly field: string | null;
    }
  | { readonly type: "pong"; readonly cursor: string }
  | {
      readonly type: "presence";
      readonly id: string;
      readonly event: string;
      readonly members: readonly {
        readonly key: string;
        readonly caller: RawCaller;
        readonly state: unknown;
        readonly self?: boolean | null;
      }[];
    }
  | {
      readonly type: "broadcast";
      readonly id: string;
      readonly event: string;
      readonly payload: unknown;
      readonly from: RawCaller;
    }
  | {
      readonly type: "resumed";
      readonly complete: boolean;
      readonly reason: string | null;
      readonly cursor: string;
    };

type Json = Record<string, unknown>;

const isObject = (value: unknown): value is Json =>
  typeof value === "object" && value !== null && !Array.isArray(value);
const str = (value: unknown): value is string => typeof value === "string";
const strOrNull = (value: unknown): value is string | null =>
  value === null || value === undefined || typeof value === "string";

function caller(value: unknown): RawCaller | null {
  if (!isObject(value) || !str(value.type) || !strOrNull(value.user_id)) {
    return null;
  }
  return { type: value.type, user_id: value.user_id ?? null };
}

function int(value: unknown, fallback: number): number {
  return typeof value === "number" && Number.isInteger(value) && value > 0
    ? value
    : fallback;
}

/**
 * Parses one text frame. Answers `null` for anything that is not a frame the SDK reads: not JSON, no string `type`,
 * a type it does not know (a newer server may add one), or a known type missing a field it needs.
 */
export function parseFrame(text: string): ServerFrame | null {
  let value: unknown;
  try {
    value = JSON.parse(text);
  } catch {
    return null;
  }
  if (!isObject(value) || !str(value.type)) {
    return null;
  }

  const v = value;
  switch (v.type) {
    case "ready": {
      const who = caller(v.caller);
      if (who === null || !str(v.cursor) || !strOrNull(v.expires_at)) {
        return null;
      }
      const limits = isObject(v.limits) ? v.limits : {};
      return {
        type: "ready",
        caller: who,
        expiresAt: v.expires_at ?? null,
        cursor: v.cursor,
        limits: {
          maxSubscriptions: int(
            limits.max_subscriptions,
            defaultLimits.maxSubscriptions,
          ),
          maxMessageBytes: int(
            limits.max_message_bytes,
            defaultLimits.maxMessageBytes,
          ),
          maxMessagesPerWindow: int(
            limits.max_messages_per_window,
            defaultLimits.maxMessagesPerWindow,
          ),
          windowSeconds: int(
            limits.window_seconds,
            defaultLimits.windowSeconds,
          ),
          maxPresenceStateBytes: int(
            limits.max_presence_state_bytes,
            defaultLimits.maxPresenceStateBytes,
          ),
          maxBroadcastBytes: int(
            limits.max_broadcast_bytes,
            defaultLimits.maxBroadcastBytes,
          ),
        },
      };
    }
    case "subscribed":
      return str(v.id) ? { type: "subscribed", id: v.id } : null;
    case "unsubscribed":
      return str(v.id) && str(v.reason)
        ? { type: "unsubscribed", id: v.id, reason: v.reason }
        : null;
    case "event": {
      const event = v.event;
      if (
        !Array.isArray(v.subscriptions) ||
        !v.subscriptions.every(str) ||
        !str(v.cursor) ||
        !isObject(event) ||
        !str(event.id) ||
        !str(event.type) ||
        !str(event.topic) ||
        !str(event.occurred_at)
      ) {
        return null;
      }
      return {
        type: "event",
        subscriptions: v.subscriptions,
        cursor: v.cursor,
        event: {
          id: event.id,
          type: event.type,
          topic: event.topic,
          occurred_at: event.occurred_at,
          data: event.data,
          truncated: event.truncated === true,
        },
      };
    }
    case "error":
      if (
        !str(v.code) ||
        !strOrNull(v.hint) ||
        !strOrNull(v.id) ||
        !strOrNull(v.field)
      ) {
        return null;
      }
      return {
        type: "error",
        code: v.code,
        message: str(v.message) ? v.message : v.code,
        hint: v.hint ?? null,
        id: v.id ?? null,
        field: v.field ?? null,
      };
    case "pong":
      return str(v.cursor) ? { type: "pong", cursor: v.cursor } : null;
    case "presence": {
      if (!str(v.id) || !str(v.event) || !Array.isArray(v.members)) {
        return null;
      }
      const members = [];
      for (const m of v.members as unknown[]) {
        const who = isObject(m) ? caller(m.caller) : null;
        if (!isObject(m) || !str(m.key) || who === null) {
          return null;
        }
        members.push({
          key: m.key,
          caller: who,
          state: m.state,
          self: m.self === true,
        });
      }
      return { type: "presence", id: v.id, event: v.event, members };
    }
    case "broadcast": {
      const from = caller(v.from);
      return str(v.id) && str(v.event) && from !== null
        ? {
            type: "broadcast",
            id: v.id,
            event: v.event,
            payload: v.payload ?? null,
            from,
          }
        : null;
    }
    case "resumed":
      return typeof v.complete === "boolean" &&
        strOrNull(v.reason) &&
        str(v.cursor)
        ? {
            type: "resumed",
            complete: v.complete,
            reason: v.reason ?? null,
            cursor: v.cursor,
          }
        : null;
    default:
      return null;
  }
}
