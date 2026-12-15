// Backs up the rows of one project now, waits for the backup, then lists the project's backups with whether each one
// can still be restored. Sign in with `orvano login` first, then run it with Node 26:
//   ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=orl_... ORVANO_PROJECT=prj_... node project-backup.ts
// It calls the API with fetch; @orvano/management calls the same endpoints (db_backup.create, get and list).
const baseUrl = process.env.ORVANO_URL;
const token = process.env.ORVANO_TOKEN;
const project = process.env.ORVANO_PROJECT;
if (!baseUrl || !token || !project) {
  console.error("Set ORVANO_URL, ORVANO_TOKEN and ORVANO_PROJECT first.");
  process.exit(1);
}

type DbBackup = {
  id: string;
  kind: "nightly" | "manual" | "pre_restore" | "project";
  status: "queued" | "running" | "succeeded" | "failed";
  created_at: string;
  failure_reason: string | null;
  schema_matches: boolean;
  restorable: boolean;
};

const headers = {
  Authorization: `Bearer ${token}`,
  "Orvano-Project": project,
};

async function call<T>(method: string, path: string): Promise<T> {
  const response = await fetch(new URL(path, baseUrl), { method, headers });
  if (!response.ok) {
    const problem = (await response.json()) as { code: string; hint?: string };
    throw new Error(`${problem.code}: ${problem.hint ?? response.statusText}`);
  }
  return (await response.json()) as T;
}

let backup = await call<DbBackup>("POST", "/v1/db/backups");
while (backup.status === "queued" || backup.status === "running") {
  await new Promise((resolve) => setTimeout(resolve, 3_000));
  backup = await call<DbBackup>("GET", `/v1/db/backups/${backup.id}`);
}

if (backup.status === "failed") {
  console.error(`The backup failed: ${backup.failure_reason}`);
  process.exit(1);
}
console.log(`Backed up as ${backup.id}.`);

const list = await call<{ data: DbBackup[] }>("GET", "/v1/db/backups?limit=20");
for (const item of list.data) {
  const note = item.restorable
    ? "can be restored"
    : item.schema_matches
      ? "cannot be restored"
      : "schema changed";
  console.log(`${item.id}  ${item.kind}  ${item.created_at}  ${note}`);
}
