// Lists the audit events that match a set of filters, newest first, across every page.
// It runs in the browser on your Orvano console's own address, signed in as an admin, where the session cookie is sent.
type AuditActorType =
  "system" | "account" | "user" | "api_key" | "agent" | "anonymous";

type AuditEvent = {
  id: string;
  occurred_at: string;
  actor: { type: AuditActorType; id: string | null; name: string | null };
  action: string;
  target: { type: string; id: string | null };
  organization_id: string | null;
  project_id: string | null;
  diff: {
    before: Record<string, unknown> | null;
    after: Record<string, unknown> | null;
  } | null;
  ip: string | null;
  request_id: string | null;
};

type Page<T> = { data: T[]; next_cursor: string | null };

type AuditFilters = {
  project_id?: string;
  actor_type?: AuditActorType;
  actor_id?: string;
  action?: string;
  target_type?: string;
  target_id?: string;
  occurred_from?: string;
  occurred_until?: string;
  request_id?: string;
};

export async function listAuditEvents(
  filters: AuditFilters,
): Promise<AuditEvent[]> {
  const events: AuditEvent[] = [];
  let cursor: string | null = null;
  do {
    // Every page sends the same filters: a cursor only works with the query that made it.
    const query = new URLSearchParams({ ...filters, limit: "200" });
    if (cursor !== null) {
      query.set("cursor", cursor);
    }

    const response = await fetch(`/v1/audit_events?${query}`, {
      credentials: "same-origin",
      headers: { Accept: "application/json" },
    });
    if (!response.ok) {
      const problem = (await response.json()) as {
        code: string;
        detail: string;
        hint: string;
      };
      throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
    }

    const page = (await response.json()) as Page<AuditEvent>;
    events.push(...page.data);
    cursor = page.next_cursor;
  } while (cursor !== null);

  return events;
}

// Who created, renamed, rolled or revoked a key in the last 7 days?
const since = new Date(Date.now() - 7 * 24 * 60 * 60 * 1000).toISOString();
for (const event of await listAuditEvents({
  action: "api_key.*",
  occurred_from: since,
})) {
  const who = event.actor.name ?? event.actor.type;
  console.log(`${event.occurred_at} ${who} ${event.action} ${event.target.id}`);
}
