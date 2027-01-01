// The realtime hooks while mounted (spec 0048, AC-17), on a stub DOM: what they send as their props change.

import assert from "node:assert/strict";
import { test } from "node:test";

import { container } from "./dom.ts";

import { createElement, type ReactNode } from "react";
import { createRoot } from "react-dom/client";

import { usePresence, type UsePresenceOptions } from "../../src/react.ts";
import { FakeSocket, connect, flush, rig } from "../realtime/support.ts";

type Props = { room: string; state?: UsePresenceOptions["state"] };

/** Mounts one `usePresence`, and one that only watches `watching` when given; answers what changing it sends. */
async function mounted(first: Props, watching?: string) {
  const { realtime } = rig();
  const root = createRoot(container());
  function Editor(props: Props): null {
    usePresence(
      realtime,
      props.room,
      props.state === undefined ? {} : { state: props.state },
    );
    return null;
  }
  function Watcher(props: { room: string }): null {
    usePresence(realtime, props.room);
    return null;
  }
  const channels = new Map<unknown, unknown>();
  const render = async (props: Props | null): Promise<unknown[]> => {
    const children: ReactNode[] = [];
    if (watching !== undefined) {
      children.push(createElement(Watcher, { key: "w", room: watching }));
    }
    if (props !== null) {
      children.push(createElement(Editor, { key: "e", ...props }));
    }
    root.render(children);
    await settle();
    const socket = FakeSocket.last;
    if (socket.readyState === 0) {
      await connect(socket);
    }
    // The server answers every subscribe.
    for (const frame of socket.frames()) {
      if (frame.type === "subscribe" && !channels.has(frame.id)) {
        channels.set(frame.id, frame.channel);
        socket.receive({ type: "subscribed", id: frame.id });
      }
    }
    await settle();
    return socket
      .take()
      .filter((frame) => frame.type === "presence")
      .map((frame) => [channels.get(frame.id), frame.state]);
  };
  assert.deepEqual(
    await render(first),
    first.state === undefined ? [] : [[`presence.${first.room}`, first.state]],
  );
  return { render, unmount: () => root.unmount() };
}

/** Lets React render and run effects, and the hooks' delayed close run. */
async function settle(): Promise<void> {
  for (let i = 0; i < 5; i++) {
    await new Promise((resolve) => setTimeout(resolve, 2));
    await flush();
  }
}

test("usePresence sends a new room's state to that room only, when both change in one render (AC-17)", async () => {
  for (const watching of [undefined, "a"]) {
    const { render, unmount } = await mounted(
      { room: "a", state: { doc: "A" } },
      watching,
    );
    const sent = await render({ room: "b", state: { doc: "B" } });
    assert.deepEqual(
      sent.filter((frame) => (frame as unknown[])[1] !== null),
      [["presence.b", { doc: "B" }]],
    );
    unmount();
  }
});
