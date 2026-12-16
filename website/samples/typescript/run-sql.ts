// Runs one read only query in a project and prints its rows.
// It runs in the browser on your Orvano console's own address, signed in as a developer or admin, where the session cookie is sent.
const project = "prj_01jf8k2m4q0000000000000000";

type Column = { name: string; type: string };

type SqlResult = {
  columns: Column[];
  // Every value comes back as Postgres prints it, or null.
  rows: (string | null)[][];
  row_count: number;
  truncated: boolean;
  values_truncated: boolean;
  duration_ms: number;
};

type Problem = {
  code: string;
  detail: string;
  hint: string;
  errors?: { field: string; code: string; detail: string }[];
};

// A console session sends its CSRF token with every POST, read from the session.
async function csrfToken(): Promise<string> {
  const response = await fetch("/v1/account/session", {
    credentials: "same-origin",
    headers: { Accept: "application/json" },
  });
  const session = (await response.json()) as { csrf_token: string };
  return session.csrf_token;
}

async function runSql(sql: string, maxRows = 500): Promise<SqlResult> {
  const response = await fetch("/v1/db/default/sql", {
    method: "POST",
    credentials: "same-origin",
    headers: {
      Accept: "application/json",
      "Content-Type": "application/json",
      "Orvano-Project": project,
      "Orvano-Csrf": await csrfToken(),
    },
    body: JSON.stringify({ sql, max_rows: maxRows }),
  });
  if (!response.ok) {
    // db.sql_failed carries the Postgres SQLSTATE in errors[0].code, and the position in detail.
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }

  return (await response.json()) as SqlResult;
}

const result = await runSql(
  "SELECT status, count(*) AS posts FROM posts GROUP BY status ORDER BY posts DESC",
  100,
);

console.log(result.columns.map((c) => `${c.name} (${c.type})`).join(", "));
for (const row of result.rows) {
  console.log(row.map((value) => value ?? "NULL").join(" | "));
}

if (result.truncated) {
  console.log(
    `Showing the first ${result.row_count} rows. The query returned more.`,
  );
}
