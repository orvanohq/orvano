"use client";

import { useRouter } from "next/navigation";
import { useOrvano, useRealtime } from "orvano/next/client";

// Keeps the server rendered board live: any post made anywhere renders the list again, with no reload.
export function LiveBoard() {
  const orvano = useOrvano();
  const router = useRouter();
  const { status } = useRealtime(orvano.realtime, "db.default.posts", {
    onEvent: () => router.refresh(),
    onResync: () => router.refresh(),
  });
  return <p role="status">{status === "subscribed" ? "Live" : "Connecting"}</p>;
}
