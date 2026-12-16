// Sets who may read, create, update and delete the rows of a table, as a migration you plan, read and apply.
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
  sql: string[];
  warnings: Warning[];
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

// Anyone may read posts, signed in users may write them, and only the author
// (or a user labelled admin) may change or delete one.
const plan = await post("/v1/db/default/migrations", {
  description: "Open posts for reading",
  operations: [
    {
      type: "set_rules",
      table: "posts",
      rules: {
        read: ["any"],
        create: ["users"],
        update: ["owner", "label:admin"],
        delete: ["owner", "label:admin"],
      },
    },
  ],
});

// Opening a table to everyone is never silent: the plan says so before you apply.
for (const warning of plan.warnings) {
  console.log(`${warning.kind} on ${warning.target}: ${warning.message}`);
}

const applied = await post(`/v1/db/default/migrations/${plan.id}/apply`, {});
console.log(`The rules are live at schema version ${applied.version}`);
