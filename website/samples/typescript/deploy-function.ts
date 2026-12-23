// Sets a secret, deploys a function from the files of a folder as inline JSON, waits for its build, and rolls back to
// the previous deployment when you pass --rollback. It runs with an agent token holding functions.read,
// functions.write and admin (an agent can deploy and roll back, never delete):
//   ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=ora_... ORVANO_PROJECT=prj_... STRIPE_KEY=sk_... node deploy-function.ts hello ./hello
import { readdir, readFile } from "node:fs/promises";
import { join } from "node:path";

type Build = {
  id: string;
  status: "queued" | "building" | "succeeded" | "failed" | "canceled";
  deployment_id: string | null;
};

type Deployment = {
  id: string;
  build_id: string;
  active: boolean;
  created_at: string;
};

type Page<T> = { data: T[]; next_cursor: string | null };

type Problem = { code: string; detail: string; hint: string };

const base = process.env.ORVANO_URL ?? "http://localhost:8080";
const token = process.env.ORVANO_TOKEN ?? "";
const project = process.env.ORVANO_PROJECT ?? "";
const [name, folder, flag] = process.argv.slice(2);
if (!token || !project || !name || !folder) {
  console.error(
    "Set ORVANO_TOKEN and ORVANO_PROJECT, then pass the function's name and its folder.",
  );
  process.exit(2);
}

async function call<T>(
  method: "GET" | "POST",
  path: string,
  body?: unknown,
): Promise<T> {
  const response = await fetch(new URL(path, base), {
    method,
    headers: {
      Accept: "application/json",
      Authorization: `Bearer ${token}`,
      "Orvano-Project": project,
      // A retried POST with the same key is answered once, so a retry never deploys twice.
      ...(method === "POST"
        ? {
            "Content-Type": "application/json",
            "Idempotency-Key": crypto.randomUUID(),
          }
        : {}),
    },
    ...(method === "POST" ? { body: JSON.stringify(body ?? {}) } : {}),
  });
  if (!response.ok) {
    // For example secret.name_reserved (422) or function_deployment.limit_reached (409). No problem quotes a value.
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }
  return (await response.json()) as T;
}

const fn = `/v1/functions/${encodeURIComponent(name)}`;

if (flag === "--rollback") {
  // Newest first: the rollback target is the newest deployment created before the active one.
  const page = await call<Page<Deployment>>(
    "GET",
    `${fn}/deployments?limit=100`,
  );
  const active = page.data.findIndex((d) => d.active);
  const previous = active >= 0 ? page.data[active + 1] : undefined;
  if (previous === undefined) {
    console.error("There is no earlier deployment to roll back to.");
    process.exit(1);
  }
  await call<Deployment>("POST", `${fn}/deployments/${previous.id}/activate`);
  console.log(`Deployment ${previous.id} is active again.`);
  process.exit(0);
}

// The secret reaches the function's environment from its next call on. Read it from your own environment, never
// from a file you commit; the answer holds the name only.
const stripeKey = process.env.STRIPE_KEY;
if (stripeKey) {
  await call("POST", "/v1/secrets", { name: "STRIPE_KEY", value: stripeKey });
}

// Every file of the folder, as text; a binary file would go as { encoding: "base64" }.
const files: { path: string; content: string }[] = [];
for (const entry of await readdir(folder, {
  recursive: true,
  withFileTypes: true,
})) {
  if (!entry.isFile()) continue;
  const full = join(entry.parentPath, entry.name);
  const path = full
    .slice(folder.length)
    .replace(/^[/\\]+/, "")
    .replaceAll("\\", "/");
  if (path.startsWith("node_modules/")) continue;
  files.push({ path, content: await readFile(full, "utf8") });
}

const queued = await call<Build>("POST", `${fn}/deploy`, { files });
console.log(`Build ${queued.id} queued; it deploys when it succeeds.`);

let build = queued;
while (build.status === "queued" || build.status === "building") {
  await new Promise((resolve) => setTimeout(resolve, 2000));
  build = await call<Build>("GET", `${fn}/builds/${queued.id}`);
}

if (build.status !== "succeeded" || build.deployment_id === null) {
  console.error(`Build ${build.id} ended ${build.status} with no deployment.`);
  process.exit(1);
}
const deployment = await call<Deployment>(
  "GET",
  `${fn}/deployments/${build.deployment_id}`,
);
console.log(
  `Deployment ${deployment.id} ${deployment.active ? "is active" : "was made but a newer one is active"}.`,
);
