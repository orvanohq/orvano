"use client";

import { useRouter } from "next/navigation";
import { useOrvano, useRealtime } from "orvano/next/client";
import { useEffect } from "react";

// Live notes (spec 0048): the list renders on the server; this component listens on `db.default.notes` and asks Next to
// render it again when a note changes, here or on another device. The server sends only the rows the user may
// read, so it hears only their own notes.
export function LiveNotes() {
  const orvano = useOrvano();
  const router = useRouter();
  const { status } = useRealtime(orvano.realtime, "db.default.notes", {
    onEvent: () => router.refresh(),
    // The connection may have missed changes: render the list again.
    onResync: () => router.refresh(),
  });

  // Once subscribed, read once more: a note written while the channel opened would be missed otherwise.
  useEffect(() => {
    if (status === "subscribed") {
      router.refresh();
    }
  }, [status, router]);

  return (
    <p className="live" role="status">
      {status === "subscribed" ? "Live" : "Connecting"}
    </p>
  );
}
