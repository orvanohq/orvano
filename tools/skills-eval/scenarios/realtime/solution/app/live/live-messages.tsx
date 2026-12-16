"use client";

import { createClient } from "orvano";
import { useEffect, useState } from "react";

interface Message {
  readonly id: string;
  readonly body: string;
}

export function LiveMessages({
  url,
  project,
}: {
  url: string;
  project: string;
}) {
  const [messages, setMessages] = useState<Message[]>([]);

  useEffect(() => {
    const client = createClient({ url, project, storage: null });
    const channel = client.realtime.channel("db.default.messages");
    const load = async () => {
      const { data } = await client.db
        .from("messages")
        .select("id,body")
        .limit(100);
      setMessages(
        data.map((row) => ({ id: String(row.id), body: String(row.body) })),
      );
    };
    // Subscribe first, then read the list, so nothing created in between is missed.
    channel.on("status", (status) => {
      if (status === "subscribed") {
        void load();
      }
    });
    channel.on("resync", () => {
      void load();
    });
    channel.on("event", (event) => {
      if (event.type === "db.row.created") {
        // A row event's payload is { table, row }.
        const { row } = event.data as { row: { id: string; body: string } };
        setMessages((now) =>
          now.some((m) => m.id === row.id)
            ? now
            : [...now, { id: row.id, body: row.body }],
        );
      }
    });
    return () => {
      client.dispose();
    };
  }, [url, project]);

  return (
    <ul aria-label="Messages">
      {messages.map((message) => (
        <li key={message.id}>{message.body}</li>
      ))}
    </ul>
  );
}
