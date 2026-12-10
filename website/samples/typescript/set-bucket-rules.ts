// Makes a bucket where each signed in user keeps private files: users may upload, and only a file's owner may read,
// replace, change or delete it. It runs in the browser on your Orvano console's own address, signed in as a developer
// or admin, where the session cookie is sent.
const project = "prj_01jf8k2m4q0000000000000000";

type BucketRules = {
  read: string[];
  create: string[];
  update: string[];
  delete: string[];
};

type Bucket = { name: string; public: boolean; rules: BucketRules };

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

async function send(
  method: "POST" | "PATCH",
  path: string,
  body: unknown,
): Promise<Bucket> {
  const response = await fetch(path, {
    method,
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

  return (await response.json()) as Bucket;
}

const bucket = await send("POST", "/v1/storage/buckets", {
  name: "documents",
  max_file_size: 10 * 1024 * 1024,
  rules: {
    read: ["owner"],
    create: ["users"],
    update: ["owner"],
    delete: ["owner"],
  },
});
console.log(`${bucket.name}: read ${bucket.rules.read.join(", ")}`);

// Later, let a support team read every file too. A list you leave out keeps its value.
const changed = await send("PATCH", "/v1/storage/buckets/documents", {
  rules: { read: ["owner", "label:support"] },
});
console.log(`${changed.name}: read ${changed.rules.read.join(", ")}`);
