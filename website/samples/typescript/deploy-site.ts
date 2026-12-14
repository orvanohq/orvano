// Uploads a built site as a new deployment, the way `orvano sites deploy` does, for a CI job that has Node but not the
// CLI. Pass --prod to send it to production at once, or --rollback (with no archive) to move production back to the
// deployment it replaced. Sites take a member's CLI login token (orl_..., from `orvano login`) in this release:
//   ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=orl_... ORVANO_PROJECT=prj_... node deploy-site.ts shop dist.zip --prod
// The archive is a .zip or a .tar.gz of the built folder (dist, out or build); Orvano decides which from its first bytes.
import { readFile } from "node:fs/promises";

type Deployment = {
  id: string;
  url: string | null;
  production: boolean;
  file_count: number;
  total_bytes: number;
  fallback: string | null;
};

type Site = {
  name: string;
  url: string | null;
  production_deployment_id: string | null;
  previous_production_deployment_id: string | null;
};

type Problem = { code: string; detail: string; hint: string };

const url = process.env.ORVANO_URL;
const token = process.env.ORVANO_TOKEN;
const project = process.env.ORVANO_PROJECT;
const [site, archive, flag] = process.argv.slice(2);
if (!url || !token || !project || !site || !archive) {
  console.error(
    "Set ORVANO_URL, ORVANO_TOKEN and ORVANO_PROJECT, then pass the site's name and the archive's path (or --rollback).",
  );
  process.exit(2);
}

const base = `${url}/v1/sites/${encodeURIComponent(site)}`;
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
    // For example site_deployment.archive_invalid (422) naming the archive rule broken, or
    // site.no_previous_deployment (409) on a rollback with nothing to go back to.
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }
  return (await response.json()) as T;
}

if (archive === "--rollback") {
  // Production and the previous deployment swap places, so a second rollback undoes the first.
  const rolledBack = await call<Site>("/rollback", {
    method: "POST",
    headers: { "Idempotency-Key": crypto.randomUUID() },
  });
  console.log(
    `${rolledBack.name} now serves ${rolledBack.production_deployment_id} at ${rolledBack.url}.`,
  );
  process.exit(0);
}

// One multipart part named archive. fallback=index.html serves the app's page for every route with no file, the way a
// single page app needs. The Idempotency-Key makes a retried upload answer the same deployment.
const query = new URLSearchParams({ fallback: "index.html" });
if (flag === "--prod") query.set("promote", "true");
const form = new FormData();
form.append("archive", new Blob([await readFile(archive)]), "site.zip");
const deployment = await call<Deployment>(`/deployments?${query}`, {
  method: "POST",
  body: form,
  headers: { "Idempotency-Key": crypto.randomUUID() },
});

console.log(
  `Deployment ${deployment.id}: ${deployment.file_count} files, ${deployment.total_bytes} bytes.`,
);
console.log(`Preview: ${deployment.url}`);
if (deployment.production) {
  const current = await call<Site>("");
  console.log(`Production: ${current.url}`);
}
