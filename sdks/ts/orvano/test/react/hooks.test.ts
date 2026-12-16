// The realtime hooks while a page renders on the server (spec 0048, AC-17): they open nothing and answer pending.
// Mounting, unmounting and the strict mode remount run in a real browser in the Next.js sample's Playwright suite.

import assert from "node:assert/strict";
import { test } from "node:test";

import { createElement } from "react";
import { renderToString } from "react-dom/server";

import {
  useBroadcast,
  usePresence,
  useRealtime,
  useRealtimeStatus,
} from "../../src/react.ts";
import * as fromNext from "../../src/next/client.ts";
import { FakeSocket, rig } from "../realtime/support.ts";

test("the hooks open nothing while rendering on the server and answer pending and idle (AC-17)", () => {
  const { realtime } = rig();
  function Live() {
    const notes = useRealtime(realtime, "db.default.notes", {
      filter: { done: false },
      onEvent: () => undefined,
    });
    const room = usePresence(realtime, "doc.1", { state: { name: "a" } });
    const cast = useBroadcast(realtime, "doc.1");
    const status = useRealtimeStatus(realtime);
    return createElement(
      "p",
      null,
      `${notes.status}|${room.status}|${String(room.members.length)}|${cast.status}|${String(cast.send("x"))}|${status}`,
    );
  }
  const html = renderToString(createElement(Live));
  assert.match(html, /pending\|pending\|0\|pending\|false\|idle/);
  assert.equal(FakeSocket.all.length, 0);
  assert.equal(realtime.status, "idle");
});

test("the hooks take no realtime client and answer pending", () => {
  function Off() {
    const notes = useRealtime(null, "db.default.notes");
    return createElement(
      "p",
      null,
      `${notes.status}|${useRealtimeStatus(undefined)}`,
    );
  }
  assert.match(renderToString(createElement(Off)), /pending\|idle/);
});

test("orvano/next/client exports the same hooks as orvano/react", () => {
  assert.equal(fromNext.useRealtime, useRealtime);
  assert.equal(fromNext.usePresence, usePresence);
  assert.equal(fromNext.useBroadcast, useBroadcast);
  assert.equal(fromNext.useRealtimeStatus, useRealtimeStatus);
});
