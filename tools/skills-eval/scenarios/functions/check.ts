// The functions scenario (spec 0081): the function's runtime and invoke rule, the secret's name, and the handler's
// answer. The handler runs in a child process with the agent's environment (never in the runner), loaded the way
// the node22 runtime loads it.

import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

import { data, jsonField, obj } from "../../src/api.ts";
import type { CheckContext } from "../../src/checks.ts";

const entry = fileURLToPath(
  new URL("../../../../runtimes/node22/shim/entry.mjs", import.meta.url),
);

export default async function check(t: CheckContext): Promise<void> {
  const fn = await t.manage.send("GET", "/v1/functions/greet");
  t.expect(
    "function_exists",
    fn.status === 200,
    `function greet answered ${fn.status}`,
  );
  const body = obj(fn.body);
  t.expect(
    "runtime",
    body.runtime === "node22",
    `runtime ${JSON.stringify(body.runtime)}`,
  );
  const invoke = body.invoke;
  t.expect(
    "invoke_rule",
    Array.isArray(invoke) && invoke.length === 1 && invoke[0] === "users",
    `invoke ${JSON.stringify(invoke)}`,
  );

  const secrets = await t.manage.send("GET", "/v1/secrets");
  t.expect(
    "secret_set",
    secrets.status === 200 &&
      data(secrets).some((s) => s.name === "GREETING_PREFIX"),
    `secret.list answered ${secrets.status}`,
  );

  const runner = join(t.dir, "..", "tmp", "eval-run-handler.mjs");
  mkdirSync(join(t.dir, "..", "tmp"), { recursive: true });
  writeFileSync(
    runner,
    [
      `import { loadHandler } from ${JSON.stringify(entry)};`,
      `const handler = await loadHandler(${JSON.stringify(join(t.dir, "functions", "greet"))});`,
      `const response = await handler(new Request("http://fn.local/?name=Ada"));`,
      `console.log("STATUS " + response.status);`,
      `console.log("BODY " + (await response.text()));`,
    ].join("\n"),
  );
  const ran = await t.run(`node ${JSON.stringify(runner)}`, {
    timeoutMs: 60_000,
  });
  const status = /STATUS (\d+)/.exec(ran.out)?.[1];
  const answer = /BODY (.*)/.exec(ran.out)?.[1] ?? "";
  const hello = jsonField(answer, "hello");
  t.expect(
    "handler_answers",
    ran.code === 0 && status === "200" && hello === "Ada",
    ran.code === 0
      ? `GET /?name=Ada answered ${status ?? "nothing"}: ${answer.slice(0, 200)}`
      : `the handler did not load or run: ${ran.out.slice(-300)}`,
  );
}
