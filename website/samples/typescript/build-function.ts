// Uploads a function's source and follows its build to the end, the way `orvano functions build` does, for a CI job
// that has Node but not the CLI. It runs with an agent token holding functions.read and functions.write:
// ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=ora_... node build-function.ts hello source.zip
// The archive is a .zip or a .tar.gz of the function's folder; Orvano decides which from its first bytes.
import { readFile } from "node:fs/promises";

const url = process.env.ORVANO_URL;
const token = process.env.ORVANO_TOKEN;
const [name, archive] = process.argv.slice(2);
if (!url || !token || !name || !archive) {
  console.error(
    "Set ORVANO_URL and ORVANO_TOKEN, then pass the function's name and the archive's path.",
  );
  process.exit(2);
}

type Build = {
  id: string;
  status: "queued" | "building" | "succeeded" | "failed" | "canceled";
  failure: { reason: string; exit_code: number | null } | null;
  duration_ms: number | null;
};

type LogPage = {
  lines: {
    seq: number;
    stream: "stdout" | "stderr" | "system";
    text: string;
  }[];
  next_after: number;
  done: boolean;
  truncated: boolean;
};

type Problem = { code: string; detail: string; hint: string };

const base = `${url}/v1/functions/${encodeURIComponent(name)}/builds`;
const auth = { Authorization: `Bearer ${token}` };

async function call<T>(path: string, init: RequestInit = {}): Promise<T> {
  const response = await fetch(`${base}${path}`, {
    ...init,
    headers: { ...auth, Accept: "application/json", ...init.headers },
  });
  if (!response.ok) {
    // For example function_build.source_invalid (422) naming the archive rule broken, or function_build.limit_reached (409).
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }
  return (await response.json()) as T;
}

// One multipart part named source. The Idempotency-Key makes a retried upload answer the same build.
const form = new FormData();
form.append("source", new Blob([await readFile(archive)]), "source.zip");
const queued = await call<Build>("", {
  method: "POST",
  body: form,
  headers: { "Idempotency-Key": crypto.randomUUID() },
});
console.log(`Build ${queued.id} queued.`);

// Each read waits up to 25 seconds for new lines, so this loop sends few requests while the build runs.
let after = 0;
for (;;) {
  const page = await call<LogPage>(`/${queued.id}/logs?after=${after}&wait=25`);
  for (const line of page.lines) {
    const out = line.stream === "stdout" ? process.stdout : process.stderr;
    out.write(`${line.stream === "system" ? "orvano: " : ""}${line.text}\n`);
  }
  after = page.next_after;
  if (page.done) break;
}

const build = await call<Build>(`/${queued.id}`);
if (build.status !== "succeeded") {
  const reason = build.failure?.reason ?? build.status;
  console.error(`Build ${build.id} ended ${build.status}: ${reason}.`);
  process.exit(1);
}
console.log(`Build ${build.id} succeeded in ${build.duration_ms} ms.`);
