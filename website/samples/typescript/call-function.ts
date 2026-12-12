// Calls the function hello from your server with the TypeScript SDK and prints what it answered, then shows how a
// failed call reads. Run it with Node 26:
//   ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_API_KEY=ork_... node call-function.ts
// The key needs the scope functions.write, which passes every function's invoke rule.
import { createAdminClient, OrvanoApiError } from "orvano/server";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
const apiKey = process.env.ORVANO_API_KEY;
if (!url || !project || !apiKey) {
  console.error(
    "Set ORVANO_URL, ORVANO_PROJECT and ORVANO_API_KEY (a server key) first.",
  );
  process.exit(1);
}

const admin = createAdminClient({ url, project, apiKey });

try {
  const answer = await admin.function.invoke("hello", {
    method: "POST",
    path: "/orders",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({ sku: "mug", quantity: 2 }),
  });
  console.log(
    `hello answered ${answer.status} in ${answer.duration_ms} ms (run ${answer.run_id}).`,
  );
  if (answer.body_encoding === "utf8") {
    console.log(answer.body);
  }
} catch (error) {
  if (!(error instanceof OrvanoApiError)) {
    throw error;
  }
  // function_call.timeout, function_call.crashed and the other failures name the run in the Orvano-Run header,
  // so you can read its log lines in the console or with `orvano functions runs get hello <run>`.
  console.error(`${error.code}: ${error.detail}`);
  process.exit(1);
}
