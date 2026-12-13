// Links a function to a folder of a GitHub repository, then builds and deploys the branch's newest commit now and
// waits for it. It runs with a CLI login token, or an agent token holding functions.write and admin (a link changes
// what runs, so an agent needs admin for it):
//   ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=ora_... ORVANO_PROJECT=prj_... node github-link.ts hello acme/api main functions/hello
type GitHubLink = {
  function: string;
  repository: string;
  branch: string;
  folder: string;
  last_build: { id: string; status: string; git_commit: string } | null;
};

type Build = {
  id: string;
  status: "queued" | "building" | "succeeded" | "failed" | "canceled";
  failure: string | null;
  deployment_id: string | null;
  git: { repository: string; branch: string; commit: string } | null;
};

type Problem = { code: string; detail: string; hint: string };

const base = process.env.ORVANO_URL ?? "http://localhost:8080";
const token = process.env.ORVANO_TOKEN ?? "";
const project = process.env.ORVANO_PROJECT ?? "";
const [name, repository, branch, folder = ""] = process.argv.slice(2);
if (!token || !project || !name || !repository || !branch) {
  console.error(
    "Set ORVANO_TOKEN and ORVANO_PROJECT, then pass the function's name, owner/name, the branch and the folder.",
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

const fn = `/v1/functions/${encodeURIComponent(name)}`;

// Setting the same repository, branch and folder again changes nothing, so this is safe to run every time.
const link = await call<GitHubLink>("POST", `${fn}/github`, {
  repository,
  branch,
  folder,
});
console.log(
  `${link.function} deploys from ${link.branch} of ${link.repository}/${link.folder}.`,
);

const queued = await call<Build>("POST", `${fn}/github/deploy`);
console.log(`Build ${queued.id} of ${queued.git?.commit ?? "?"} queued.`);

let build = queued;
while (build.status === "queued" || build.status === "building") {
  await new Promise((resolve) => setTimeout(resolve, 2000));
  build = await call<Build>("GET", `${fn}/builds/${queued.id}`);
}

if (build.status !== "succeeded" || build.deployment_id === null) {
  console.error(
    `Build ${build.id} ended ${build.status}${build.failure ? ` (${build.failure})` : ""}.`,
  );
  process.exit(1);
}
console.log(`Deployment ${build.deployment_id} is live.`);
