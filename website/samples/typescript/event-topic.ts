// Reads one Orvano event envelope and prints its topic, the name you route on.
// Run it with Node 26: node event-topic.ts '<the event as JSON>'
type ActorType = "system" | "account" | "user" | "api_key" | "agent";

type EventEnvelope = {
  id: string;
  type: string;
  resource: string | null;
  organization_id: string | null;
  project_id: string | null;
  actor: { type: ActorType; id: string | null };
  occurred_at: string;
  payload: unknown;
};

// With no resource the topic is the type. With one, the resource takes the middle part:
// db.row.created about the table posts of the database default (resource default.posts) becomes db.default.posts.created.
function topicOf(event: EventEnvelope): string {
  if (event.resource === null) {
    return event.type;
  }

  const [first, , last] = event.type.split(".");
  return `${first}.${event.resource}.${last}`;
}

const text = process.argv[2];
if (!text) {
  console.error(
    "Pass an event as JSON, for example the body of a webhook delivery.",
  );
  process.exit(1);
}

const event = JSON.parse(text) as EventEnvelope;
const who = event.actor.id ?? "Orvano itself";
console.log(`${event.id}: ${topicOf(event)}, caused by ${who}`);
