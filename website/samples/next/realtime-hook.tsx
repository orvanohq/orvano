// A client component that keeps a Server Component's list live, and shows who else is on the page.
"use client";

import { useRouter } from "next/navigation";
import { useOrvano, usePresence, useRealtime } from "orvano/next/client";

export function LiveNotes({ userName }: { userName: string }) {
  const orvano = useOrvano();
  const router = useRouter();

  // Opens db.default.notes in an effect and closes it on unmount. The callbacks may change on every render.
  const { status, error } = useRealtime(orvano.realtime, "db.default.notes", {
    filter: { done: false },
    // A note changed here or on another device: render the server list again.
    onEvent: () => router.refresh(),
    // The connection may have missed changes: render it again too.
    onResync: () => router.refresh(),
  });

  // Joins presence.notes with this state; leaves on unmount.
  const { members } = usePresence(orvano.realtime, "notes", {
    state: { name: userName },
  });

  if (error !== null) {
    return <p role="alert">{error.message}</p>;
  }
  return (
    <p role="status">
      {status === "subscribed" ? "Live" : "Connecting"} · {members.length} here
    </p>
  );
}
