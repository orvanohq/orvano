"use client";

// The `orvano/react` entry (spec 0048, AC-17): realtime hooks for any React app (Next.js, Vite, React Native). It
// imports only React and the SDK core. Named re-exports only.

export {
  useBroadcast,
  usePresence,
  useRealtime,
  useRealtimeStatus,
} from "./react/hooks.ts";
export type {
  UseBroadcastOptions,
  UsePresenceOptions,
  UseRealtimeOptions,
} from "./react/hooks.ts";
