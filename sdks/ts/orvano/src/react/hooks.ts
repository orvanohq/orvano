"use client";

// React hooks for realtime channels (spec 0048, AC-17). Each opens its channel in an effect and closes it on unmount;
// a close waits one macrotask so a remount of the same channel (React strict mode) takes it over. During server
// rendering they open nothing.

import {
  useCallback,
  useEffect,
  useRef,
  useState,
  useSyncExternalStore,
} from "react";

import type {
  BroadcastChannel,
  BroadcastMessage,
  ChannelFilter,
  ChannelStatus,
  PresenceChannel,
  PresenceMember,
  RealtimeChannel,
  RealtimeEvent,
} from "../core/realtime/channels.ts";
import type { OrvanoRealtimeError } from "../core/realtime/errors.ts";
import type {
  OrvanoRealtime,
  RealtimeStatus,
} from "../core/realtime/realtime.ts";

type AnyHandle = RealtimeChannel | PresenceChannel | BroadcastChannel;

type Entry = {
  readonly handle: AnyHandle;
  refs: number;
  timer: ReturnType<typeof setTimeout> | null;
};

/** Open channels by realtime client and key, shared by the hooks that name the same one. */
const entries = new WeakMap<OrvanoRealtime, Map<string, Entry>>();

function acquire<H extends AnyHandle>(
  realtime: OrvanoRealtime,
  key: string,
  open: () => H,
): H {
  let byKey = entries.get(realtime);
  if (byKey === undefined) {
    byKey = new Map();
    entries.set(realtime, byKey);
  }
  const entry = byKey.get(key);
  if (entry !== undefined && entry.handle.status !== "closed") {
    entry.refs++;
    if (entry.timer !== null) {
      clearTimeout(entry.timer);
      entry.timer = null;
    }
    return entry.handle as H;
  }
  const handle = open();
  byKey.set(key, { handle, refs: 1, timer: null });
  return handle;
}

function release(realtime: OrvanoRealtime, key: string): void {
  const byKey = entries.get(realtime);
  const entry = byKey?.get(key);
  if (byKey === undefined || entry === undefined) {
    return;
  }
  entry.refs--;
  if (entry.refs > 0) {
    return;
  }
  // One macrotask, so strict mode's unmount and mount keep the subscription.
  entry.timer = setTimeout(() => {
    if (entry.refs === 0 && byKey.get(key) === entry) {
      byKey.delete(key);
      entry.handle.close();
    }
  }, 0);
}

/** The states the hooks of one room track, newest last, and whose state the room shows. */
type RoomStates = {
  readonly states: Map<object, Readonly<Record<string, unknown>>>;
  shown: object | null;
};

const roomStates = new WeakMap<PresenceChannel, RoomStates>();

/** Shows `state` in the room for the hook `owner`. The hooks of one room share its one state: the last one wins. */
function show(
  handle: PresenceChannel,
  owner: object,
  state: Readonly<Record<string, unknown>>,
): void {
  handle.track(state);
  let room = roomStates.get(handle);
  if (room === undefined) {
    room = { states: new Map(), shown: null };
    roomStates.set(handle, room);
  }
  room.states.delete(owner);
  room.states.set(owner, state);
  room.shown = owner;
}

/** Forgets the state of `owner`. When the room showed it, another hook's takes its place, or the room is left. */
function withdraw(handle: PresenceChannel, owner: object): void {
  const room = roomStates.get(handle);
  room?.states.delete(owner);
  if (room?.shown !== owner) {
    return;
  }
  room.shown = null;
  const next = [...room.states].at(-1);
  if (next === undefined) {
    handle.untrack();
  } else {
    show(handle, ...next);
  }
}

/** The filter as JSON with its keys sorted, so `{ a, b }` and `{ b, a }` name the same channel. */
function filterKey(filter: ChannelFilter | undefined): string {
  if (filter === undefined) {
    return "";
  }
  return JSON.stringify(
    Object.keys(filter)
      .sort()
      .map((key) => [key, filter[key]]),
  );
}

/** The latest value of `value`, read by listeners that must not reopen the channel when it changes. */
function useLatest<T>(value: T): { readonly current: T } {
  const ref = useRef(value);
  useEffect(() => {
    ref.current = value;
  });
  return ref;
}

type ChannelState = {
  readonly status: ChannelStatus;
  readonly error: OrvanoRealtimeError | null;
};

const pending: ChannelState = { status: "pending", error: null };

/** What `useRealtime` takes. */
export type UseRealtimeOptions = {
  /** For `db.{database}.{table}`: 1 to 8 columns that must all equal their value. Compared by value, not identity. */
  readonly filter?: ChannelFilter;
  /** Called with each event. May change on every render. */
  readonly onEvent?: (event: RealtimeEvent) => void;
  /** Called when the channel may have missed events: fetch what it shows again. May change on every render. */
  readonly onResync?: (reason: string) => void;
  /** `false` opens nothing (and closes an open channel). Default `true`. */
  readonly enabled?: boolean;
};

/**
 * Opens the data channel `channel` (`db.{database}.{table}`, `db.{database}.{table}.{row_id}`, `storage.{bucket}` or `account`) while the
 * component is mounted, and answers its status. Fetch the data it shows once `status` is `subscribed`, and again
 * on `onResync`.
 */
export function useRealtime(
  realtime: OrvanoRealtime | null | undefined,
  channel: string,
  options: UseRealtimeOptions = {},
): ChannelState {
  const { filter, enabled = true } = options;
  const onEvent = useLatest(options.onEvent);
  const onResync = useLatest(options.onResync);
  const [state, setState] = useState<ChannelState>(pending);
  const key = `data|${channel}|${filterKey(filter)}`;
  const filterRef = useLatest(filter);

  useEffect(() => {
    if (!enabled || realtime === null || realtime === undefined) {
      setState(pending);
      return;
    }
    const handle = acquire(realtime, key, () => {
      const current = filterRef.current;
      return realtime.channel(
        channel,
        current === undefined ? undefined : { filter: current },
      );
    });
    const sync = (): void => {
      setState({ status: handle.status, error: handle.error });
    };
    sync();
    const offs = [
      handle.on("event", (event) => onEvent.current?.(event)),
      handle.on("resync", (reason) => onResync.current?.(reason)),
      handle.on("status", sync),
      handle.on("error", sync),
    ];
    return () => {
      for (const off of offs) {
        off();
      }
      release(realtime, key);
    };
  }, [realtime, channel, key, enabled, filterRef, onEvent, onResync]);

  return state;
}

/** What `usePresence` takes. */
export type UsePresenceOptions = {
  /** This client's state in the room (a JSON object); `null` leaves it; left out, the hook only watches. */
  readonly state?: Readonly<Record<string, unknown>> | null;
  /** `false` opens nothing. Default `true`. */
  readonly enabled?: boolean;
};

/** A presence room a hook opened, and what it was opened for. */
type OpenRoom = {
  readonly handle: PresenceChannel;
  readonly realtime: OrvanoRealtime;
  readonly key: string;
};

/** The presence room `presence.{room}` while mounted: its members, kept current. */
export function usePresence(
  realtime: OrvanoRealtime | null | undefined,
  room: string,
  options: UsePresenceOptions = {},
): ChannelState & { readonly members: readonly PresenceMember[] } {
  const { enabled = true } = options;
  const [state, setState] = useState<ChannelState>(pending);
  const [members, setMembers] = useState<readonly PresenceMember[]>([]);
  const [opened, setOpened] = useState<OpenRoom | null>(null);
  const key = `presence|${room}`;
  // The room this hook is in, and the hook's identity among the hooks of that room.
  const current = useRef<PresenceChannel | null>(null);

  useEffect(() => {
    if (!enabled || realtime === null || realtime === undefined) {
      setState(pending);
      setMembers([]);
      setOpened(null);
      return;
    }
    const handle = acquire(realtime, key, () => realtime.presence(room));
    const sync = (): void => {
      setState({ status: handle.status, error: handle.error });
    };
    sync();
    setMembers(handle.members);
    setOpened({ handle, realtime, key });
    current.current = handle;
    const offs = [
      handle.on("change", (change) => {
        setMembers(change.members);
      }),
      handle.on("status", sync),
      handle.on("error", sync),
    ];
    return () => {
      for (const off of offs) {
        off();
      }
      setOpened(null);
      current.current = null;
      release(realtime, key);
      // As late as the close, so a remount keeps its state; only matters when another component holds the room.
      setTimeout(() => {
        if (current.current !== handle) {
          withdraw(handle, current);
        }
      }, 0);
    };
  }, [realtime, room, key, enabled]);

  const tracked =
    options.state === undefined
      ? undefined
      : options.state === null
        ? null
        : JSON.stringify(options.state);
  const stateRef = useLatest(options.state);
  // In the render that changes the room, `opened` is still the old one: its members never get the new state.
  const handle =
    opened?.realtime === realtime && opened?.key === key ? opened.handle : null;
  useEffect(() => {
    if (handle === null) {
      return;
    }
    const latest = stateRef.current;
    if (latest === undefined) {
      withdraw(handle, current);
    } else if (latest === null) {
      roomStates.delete(handle);
      handle.untrack();
    } else {
      show(handle, current, latest);
    }
  }, [handle, tracked, stateRef]);

  return { ...state, members };
}

/** What `useBroadcast` takes. */
export type UseBroadcastOptions = {
  /** Called with each broadcast another connection sends to the room. May change on every render. */
  readonly onMessage?: (message: BroadcastMessage) => void;
  /** `false` opens nothing. Default `true`. */
  readonly enabled?: boolean;
};

/** The broadcast room `broadcast.{room}` while mounted, and `send`, which answers `false` when it sent nothing. */
export function useBroadcast(
  realtime: OrvanoRealtime | null | undefined,
  room: string,
  options: UseBroadcastOptions = {},
): ChannelState & {
  readonly send: (event: string, payload?: unknown) => boolean;
} {
  const { enabled = true } = options;
  const onMessage = useLatest(options.onMessage);
  const [state, setState] = useState<ChannelState>(pending);
  const handleRef = useRef<BroadcastChannel | null>(null);
  const key = `broadcast|${room}`;

  useEffect(() => {
    if (!enabled || realtime === null || realtime === undefined) {
      setState(pending);
      return;
    }
    const opened = acquire(realtime, key, () => realtime.broadcast(room));
    handleRef.current = opened;
    const sync = (): void => {
      setState({ status: opened.status, error: opened.error });
    };
    sync();
    const offs = [
      opened.on("message", (message) => onMessage.current?.(message)),
      opened.on("status", sync),
      opened.on("error", sync),
    ];
    return () => {
      for (const off of offs) {
        off();
      }
      handleRef.current = null;
      release(realtime, key);
    };
  }, [realtime, room, key, enabled, onMessage]);

  const send = useCallback(
    (event: string, payload?: unknown): boolean =>
      handleRef.current?.send(event, payload) ?? false,
    [],
  );
  return { ...state, send };
}

const noop = (): void => undefined;

/** The realtime client's status, kept current; `idle` while the page renders on the server. */
export function useRealtimeStatus(
  realtime: OrvanoRealtime | null | undefined,
): RealtimeStatus {
  const subscribe = useCallback(
    (onChange: () => void) => realtime?.on("status", onChange) ?? noop,
    [realtime],
  );
  return useSyncExternalStore(
    subscribe,
    () => realtime?.status ?? "idle",
    () => "idle",
  );
}
