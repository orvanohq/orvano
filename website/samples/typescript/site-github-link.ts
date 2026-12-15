// Links a site to a folder of a GitHub repository, deploys the head of a branch now (the production branch to
// production, any other branch as a preview) and prints the site's preview aliases. It runs with a CLI login token:
//   ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=orl_... ORVANO_PROJECT=prj_... node site-github-link.ts shop acme/web main apps/web
type SiteGitHubLink = {
  site: string;
  repository: string;
  production_branch: string;
  folder: string;
  previews: "all" | "pull_requests" | "none";
  last_deployment: {
    id: string;
    status: string;
    git: { branch: string; commit: string; target: "production" | "preview" };
  } | null;
};

type Deploy = {
  branch: string;
  commit: string;
  target: "production" | "preview";
};

type Alias = {
  label: string;
  url: string | null;
  kind: "branch" | "pull_request";
  branch: string;
  pull_request: number | null;
  deployment_id: string | null;
  closed: boolean;
};

type Page<T> = { data: T[]; next_cursor: string | null };

type Problem = { code: string; detail: string; hint: string };

const base = process.env.ORVANO_URL ?? "http://localhost:8080";
const token = process.env.ORVANO_TOKEN ?? "";
const project = process.env.ORVANO_PROJECT ?? "";
const [site, repository, productionBranch, folder = "", branch] =
  process.argv.slice(2);
if (!token || !project || !site || !repository || !productionBranch) {
  console.error(
    "Set ORVANO_TOKEN and ORVANO_PROJECT, then pass the site's name, owner/name, the production branch, the folder and, if you like, a branch to deploy.",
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
    // For example github.repository_not_found (422): install the App on the repository first.
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }
  return (await response.json()) as T;
}

const path = `/v1/sites/${encodeURIComponent(site)}`;

// Setting the same values again changes nothing, so this is safe to run every time.
const link = await call<SiteGitHubLink>("POST", `${path}/github`, {
  repository,
  production_branch: productionBranch,
  folder,
  previews: "all",
});
console.log(
  `${link.site} deploys ${link.production_branch} of ${link.repository}/${link.folder} to production, other branches as previews.`,
);

const queued = await call<Deploy>("POST", `${path}/github/deploy`, {
  branch: branch ?? productionBranch,
});
console.log(
  `Deploying ${queued.commit.slice(0, 7)} of ${queued.branch} as ${queued.target}.`,
);

const aliases = await call<Page<Alias>>("GET", `${path}/aliases`);
for (const alias of aliases.data) {
  console.log(
    `${alias.label}: ${alias.closed ? "closed" : (alias.url ?? "waiting for its first deployment")}`,
  );
}
