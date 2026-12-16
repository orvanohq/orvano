// Plans a migration that adds two tables, reads the plan, then applies it.
// It runs in the browser on your Orvano console's own address, signed in as a developer or admin, where the session cookie is sent.
const project = "prj_01jf8k2m4q0000000000000000";

type Warning = {
  operation: number;
  kind: "destructive" | "breaking" | "may_fail" | "locks" | "exposes";
  target: string;
  message: string;
};

type Migration = {
  id: string;
  status: "planned" | "applied" | "expired";
  stale: boolean;
  sql: string[];
  warnings: Warning[];
  confirm: string[];
  base_version: number;
  version: number | null;
};

type Problem = { code: string; detail: string; hint: string };

// A change made with the console session needs its CSRF token, read from the session.
async function csrfToken(): Promise<string> {
  const response = await fetch("/v1/account/session", {
    credentials: "same-origin",
    headers: { Accept: "application/json" },
  });
  const session = (await response.json()) as { csrf_token: string };
  return session.csrf_token;
}

async function post(path: string, body: unknown): Promise<Migration> {
  const response = await fetch(path, {
    method: "POST",
    credentials: "same-origin",
    headers: {
      Accept: "application/json",
      "Content-Type": "application/json",
      "Orvano-Project": project,
      "Orvano-Csrf": await csrfToken(),
      // A retry with the same key answers the stored result instead of planning or applying twice.
      "Idempotency-Key": crypto.randomUUID(),
    },
    body: JSON.stringify(body),
  });
  if (!response.ok) {
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }

  return (await response.json()) as Migration;
}

// Planning changes nothing yet: it checks the operations against the schema and answers the SQL it would run.
const plan = await post("/v1/db/default/migrations", {
  description: "Add authors and posts",
  operations: [
    { type: "create_table", table: "authors" },
    {
      type: "add_column",
      table: "authors",
      column: "name",
      column_type: "text",
      required: true,
    },
    { type: "create_table", table: "posts" },
    {
      type: "add_column",
      table: "posts",
      column: "title",
      column_type: "text",
      required: true,
    },
    {
      type: "add_column",
      table: "posts",
      column: "status",
      column_type: "enum",
      values: ["draft", "published"],
      default: "draft",
    },
    {
      type: "add_column",
      table: "posts",
      column: "author_id",
      column_type: "relation",
      references: "authors",
      on_delete: "cascade",
    },
    { type: "create_index", table: "posts", columns: ["status", "created_at"] },
  ],
});

for (const warning of plan.warnings) {
  console.log(`${warning.kind} on ${warning.target}: ${warning.message}`);
}

// A plan that drops something lists the names in confirm, and apply needs exactly those names back.
// Read them before you send them: this plan only adds, so the list is empty.
if (plan.confirm.length > 0) {
  throw new Error(
    `This plan drops ${plan.confirm.join(", ")}. Check it first.`,
  );
}

const applied = await post(`/v1/db/default/migrations/${plan.id}/apply`, {});
console.log(`The schema is now at version ${applied.version}`);
