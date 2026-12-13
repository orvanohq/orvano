// The code of a function (index.js on the node22 runtime, written here with its types) that an event trigger on
// user.created and a nightly cron trigger both call. Triggered calls arrive at least once, so it records each event
// ID in a "handled_events" table (one text column "id", unique) before it acts, and skips an ID it has seen.
import { createAdminClient } from "orvano/server";

type EventBody = {
  id: string;
  type: string;
  occurred_at: string;
  data: { user_id?: string; email?: string | null };
};

type CronBody = {
  trigger_id: string;
  cron: string;
  time_zone: string;
  fired_at: string;
};

export default async function handler(request: Request): Promise<Response> {
  const key = request.headers.get("orvano-key");
  const url = process.env.ORVANO_API_URL;
  const project = process.env.ORVANO_PROJECT_ID;
  if (!key || !url || !project) {
    return new Response("Not called by Orvano.", { status: 500 });
  }
  const orvano = createAdminClient({ url, project, apiKey: key });

  switch (request.headers.get("orvano-trigger")) {
    case "event": {
      const eventId = request.headers.get("orvano-event-id") ?? "";
      const event = (await request.json()) as EventBody;
      try {
        // A second delivery of the same event fails here on the unique id, so the welcome goes out once.
        await orvano.db.from("handled_events").insert({ id: eventId });
      } catch {
        return new Response(null, { status: 204 });
      }
      console.log(
        JSON.stringify({
          level: "info",
          message: "welcoming",
          type: event.type,
        }),
      );
      return new Response(null, { status: 204 });
    }
    case "cron": {
      const run = (await request.json()) as CronBody;
      console.log(
        JSON.stringify({
          level: "info",
          message: "nightly job",
          fired_at: run.fired_at,
        }),
      );
      return new Response(null, { status: 204 });
    }
    default:
      return new Response("Call me from a trigger.", { status: 400 });
  }
}
