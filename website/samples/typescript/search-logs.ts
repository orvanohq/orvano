// Finds everything one request left in a project's logs: the request itself, its function's output and the run's end.
// It runs in the browser on your Orvano console's own address, signed in as a member, where the session cookie is sent.
type LogEntry = {
  id: string;
  at: string;
  service: "api" | "functions" | "logs";
  level: "debug" | "info" | "warn" | "error";
  message: string;
  request_id: string | null;
  fields: Record<string, unknown> | null;
  method: string | null;
  route: string | null;
  operation: string | null;
  status: number | null;
  duration_ms: number | null;
  error_code: string | null;
  actor_type: string | null;
  actor_id: string | null;
  function_id: string | null;
  run_id: string | null;
  stream: "stdout" | "stderr" | null;
  outcome: string | null;
};

type Page<T> = { data: T[]; next_cursor: string | null };

type LogFilters = {
  since?: string;
  until?: string;
  service?: "api" | "functions" | "logs";
  level?: "debug" | "info" | "warn" | "error";
  request_id?: string;
  function?: string;
  q?: string;
  order?: "desc" | "asc";
};

export async function searchLogs(
  project: string,
  filters: LogFilters,
): Promise<LogEntry[]> {
  const entries: LogEntry[] = [];
  let cursor: string | null = null;
  do {
    // Every page sends the same filters: a cursor only works with the search that made it.
    const query = new URLSearchParams({ ...filters, limit: "200" });
    if (cursor !== null) {
      query.set("cursor", cursor);
    }

    const response = await fetch(`/v1/logs?${query}`, {
      credentials: "same-origin",
      headers: { Accept: "application/json", "Orvano-Project": project },
    });
    if (response.status === 429) {
      // Searches are limited per member and project; wait as long as the server asks.
      const seconds = Number(response.headers.get("Retry-After") ?? "1");
      await new Promise((resolve) => setTimeout(resolve, seconds * 1000));
      continue;
    }

    if (!response.ok) {
      const problem = (await response.json()) as {
        code: string;
        detail: string;
        hint: string;
      };
      throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
    }

    const page = (await response.json()) as Page<LogEntry>;
    entries.push(...page.data);
    cursor = page.next_cursor;
  } while (cursor !== null);

  return entries;
}

// The Orvano-Request-Id of a failed answer, oldest entry first.
for (const entry of await searchLogs("prj_01jf8k2m4q0000000000000000", {
  request_id: "req_01jf8k2m4q0000000000000000",
  order: "asc",
})) {
  console.log(`${entry.at} ${entry.service} ${entry.level} ${entry.message}`);
}
