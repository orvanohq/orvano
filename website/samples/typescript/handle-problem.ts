// Calls an Orvano endpoint and, when it fails, reads the problem+json body.
// Run it with Node 26: node handle-problem.ts https://orvano.example.com/v1/nothing
interface FieldError {
  in: "body" | "query" | "path" | "header";
  field: string;
  code: string;
  detail: string;
}

interface Problem {
  type: string;
  title: string;
  status: number;
  code: string;
  detail: string;
  hint: string;
  docs_url: string;
  request_id: string;
  errors?: FieldError[];
}

export class OrvanoError extends Error {
  readonly problem: Problem;

  constructor(problem: Problem) {
    super(`${problem.code}: ${problem.detail}`);
    this.problem = problem;
  }
}

export async function call(url: string, init?: RequestInit): Promise<Response> {
  const response = await fetch(url, init);
  const type = response.headers.get("content-type") ?? "";
  if (!response.ok && type.startsWith("application/problem+json")) {
    throw new OrvanoError((await response.json()) as Problem);
  }
  return response;
}

const url = process.argv[2];
if (!url) {
  console.error(
    "Pass a URL, for example: node handle-problem.ts https://orvano.example.com/v1/nothing",
  );
  process.exit(1);
}

try {
  const response = await call(url);
  console.log(`${response.status} ${await response.text()}`);
} catch (error) {
  if (!(error instanceof OrvanoError)) throw error;
  const { problem } = error;
  // Match on code, never on title or detail: only the code is stable.
  console.error(`${problem.status} ${problem.code}`);
  console.error(`What went wrong: ${problem.detail}`);
  console.error(`What to do: ${problem.hint}`);
  for (const field of problem.errors ?? []) {
    console.error(
      `  ${field.in} ${field.field}: ${field.code} (${field.detail})`,
    );
  }
  console.error(`More: ${problem.docs_url}`);
  console.error(`Request: ${problem.request_id}`);
  process.exit(1);
}
