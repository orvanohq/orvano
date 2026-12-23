// Creates a second database for a project from your server, adds a table to it with a migration, writes and reads
// rows in it, then lists the project's databases. Run it on your server with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_API_KEY=ork_... node databases.ts
// The key needs the scopes database.read and database.write.
import { createAdminClient, OrvanoApiError } from "orvano/server";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
const apiKey = process.env.ORVANO_API_KEY;
if (!url || !project || !apiKey) {
  console.error(
    "Set ORVANO_URL, ORVANO_PROJECT and ORVANO_API_KEY (a key with database.read and database.write) first.",
  );
  process.exit(1);
}

const admin = createAdminClient({ url, project, apiKey });

// Every project has default. A new database gets its own tables, rules, migrations and SQL console.
try {
  const created = await admin.database.create({ name: "analytics" });
  console.log(`Created ${created.name} (${created.id}), type ${created.type}`);
} catch (error) {
  if (!(
    error instanceof OrvanoApiError && error.code === "db.database_exists"
  )) {
    throw error;
  }
}

// Tables change only through a planned migration, one database at a time: the database is in the path.
async function call<T>(path: string, body: unknown): Promise<T> {
  const response = await fetch(new URL(path, url), {
    method: "POST",
    headers: {
      Authorization: `Bearer ${apiKey}`,
      "Orvano-Project": project ?? "",
      "Content-Type": "application/json",
    },
    body: JSON.stringify(body),
  });
  if (!response.ok) {
    throw new Error(
      `${path} answered ${response.status}: ${await response.text()}`,
    );
  }
  return (await response.json()) as T;
}

const plan = await call<{ id: string }>("/v1/db/analytics/migrations", {
  description: "page views",
  operations: [
    { type: "create_table", table: "page_views" },
    {
      type: "add_column",
      table: "page_views",
      column: "path",
      column_type: "text",
      required: true,
    },
  ],
});
await call(`/v1/db/analytics/migrations/${plan.id}/apply`, {});

// db.database(name) picks the database; db alone is default. Rows in one database never mix with another's.
const views = admin.db.database("analytics").from("page_views");
await views.insert({ path: "/pricing" });
console.log(`analytics.page_views has ${await views.count()} rows`);

for (const database of (await admin.database.list()).data) {
  console.log(`${database.name}: ${database.table_count} tables`);
}
