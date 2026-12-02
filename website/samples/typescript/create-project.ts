// Creates a project, then registers your web app's address on it as a platform.
// It runs in the browser on your Orvano console's own address, where the console session cookie is sent.
type Project = {
  id: string;
  organization_id: string;
  name: string;
  created_at: string;
  updated_at: string;
};

type Platform = {
  id: string;
  project_id: string;
  type: "web" | "ios" | "android";
  name: string;
  identifier: string;
  created_at: string;
  updated_at: string;
};

// A change made with the console session needs its CSRF token, read from the session.
async function csrfToken(): Promise<string> {
  const response = await fetch("/v1/account/session", {
    credentials: "same-origin",
    headers: { Accept: "application/json" },
  });
  const session = (await response.json()) as { csrf_token: string };
  return session.csrf_token;
}

async function send<T>(
  method: "POST",
  path: string,
  body: unknown,
  headers: Record<string, string>,
): Promise<T> {
  const response = await fetch(path, {
    method,
    credentials: "same-origin",
    headers: {
      Accept: "application/json",
      "Content-Type": "application/json",
      "Idempotency-Key": crypto.randomUUID(),
      ...headers,
    },
    body: JSON.stringify(body),
  });
  if (!response.ok) {
    const problem = (await response.json()) as {
      code: string;
      detail: string;
      hint: string;
    };
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }

  return (await response.json()) as T;
}

const csrf = await csrfToken();
const project = await send<Project>(
  "POST",
  "/v1/projects",
  { name: "recipes-dev" },
  { "Orvano-Csrf": csrf },
);

// Platform calls act in one project: name it in the Orvano-Project header.
const platform = await send<Platform>(
  "POST",
  "/v1/platforms",
  { type: "web", name: "Local dev", identifier: "http://localhost:5173" },
  { "Orvano-Csrf": csrf, "Orvano-Project": project.id },
);

console.log(`${project.name} (${project.id}) accepts ${platform.identifier}`);
