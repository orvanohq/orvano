// Uploads a Next.js app's source to a nextjs site and follows its build to the end, the way `orvano sites deploy`
// does, for a CI job that has Node but not the CLI. Pass --prod to send the deployment to production the moment its
// build is ready. Sites take a member's CLI login token (orl_..., from `orvano login`) in this release:
//   ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=orl_... ORVANO_PROJECT=prj_... node deploy-nextjs-site.ts shop source.zip --prod
// The archive is a .zip or a .tar.gz of the app's folder, without node_modules/, .next/ and .env*.local files.
import { readFile } from "node:fs/promises";

type Deployment = {
  id: string;
  url: string | null;
  production: boolean;
  status: "queued" | "building" | "ready" | "failed" | "expired";
  failure: { reason: string; exit_code: number | null } | null;
};

type LogPage = {
  lines: {
    seq: number;
    stream: "stdout" | "stderr" | "system";
    text: string;
    at: string;
  }[];
  next_after: number;
  done: boolean;
  truncated: boolean;
};

type Problem = { code: string; detail: string; hint: string };

const url = process.env.ORVANO_URL;
const token = process.env.ORVANO_TOKEN;
const project = process.env.ORVANO_PROJECT;
const [site, archive, flag] = process.argv.slice(2);
if (!url || !token || !project || !site || !archive) {
  console.error(
    "Set ORVANO_URL, ORVANO_TOKEN and ORVANO_PROJECT, then pass the site's name and the archive's path.",
  );
  process.exit(2);
}

const base = `${url}/v1/sites/${encodeURIComponent(site)}/deployments`;
const headers = {
  Authorization: `Bearer ${token}`,
  "Orvano-Project": project,
  Accept: "application/json",
};

async function call<T>(path: string, init: RequestInit = {}): Promise<T> {
  const response = await fetch(`${base}${path}`, {
    ...init,
    headers: { ...headers, ...init.headers },
  });
  if (!response.ok) {
    // For example site_deployment.build_limit_reached (409) when the project already runs as many builds as it may,
    // or site_deployment.archive_invalid (422) when the source has no package.json.
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }
  return (await response.json()) as T;
}

// promote=true moves production when the build is ready, never before; a failed build leaves production alone.
const query = flag === "--prod" ? "?promote=true" : "";
const form = new FormData();
form.append("archive", new Blob([await readFile(archive)]), "source.zip");
const uploaded = await call<Deployment>(query, {
  method: "POST",
  body: form,
  headers: { "Idempotency-Key": crypto.randomUUID() },
});
console.log(`Uploaded ${uploaded.id}: its build is ${uploaded.status}.`);

// Each read waits up to 20 seconds for new lines while the build runs, so the loop follows it with no polling delay.
let after = 0;
for (;;) {
  const page = await call<LogPage>(
    `/${uploaded.id}/logs?after=${after}&wait=20`,
  );
  for (const line of page.lines) {
    console.log(line.stream === "system" ? `orvano: ${line.text}` : line.text);
  }
  after = page.next_after;
  if (page.done) break;
}

const built = await call<Deployment>(`/${uploaded.id}`);
if (built.status !== "ready") {
  const code = built.failure?.exit_code;
  console.error(
    `The build failed: ${built.failure?.reason ?? built.status}${code == null ? "" : ` (exit code ${code})`}.`,
  );
  process.exit(1);
}

console.log(`Preview: ${built.url}`);
if (built.production) console.log(`It now serves production.`);
