---
name: orvano-functions
description: Use when an app needs server code on Orvano, such as an HTTP endpoint, a webhook receiver, work on an event or a schedule, or a call to another API with a secret. Writes, deploys, secures and calls Orvano functions, with triggers, secrets, run logs and limits.
license: MIT
compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
---

# Write and call Orvano functions

A function is a small HTTP handler that Orvano builds into an image and runs in a locked down sandbox, never in its own process. Each function has one runtime, any number of kept deployments (one active), an `invoke` rule saying who may call it, and up to 10 triggers. Every run gets the project's secrets as environment variables and a short lived key that acts like a server key.

## When to use

- The app needs code that must not run in the browser: a payment call with an API secret, a webhook from another service, a job after sign up, a nightly report.
- You must call, debug or change a function that already exists (`orvano functions list` or `list_functions` shows them).
- A table rule cannot express a check, and the write must go through code that checks it.

Use another skill when: the work is a plain read or write the rules can guard (`orvano-permissions`), sending email (`orvano-email`, which needs no function), or hosting a front end (`orvano-deploy-site`). For a failing call, read `orvano-debugging` too.

## Runtimes and starters

| ID         | Handler                                                                                                    |
| ---------- | ---------------------------------------------------------------------------------------------------------- |
| `node22`   | The entry module's default export takes a web `Request` and returns a `Response`. TypeScript runs as is.   |
| `dart3`    | A top level `handle` in `lib/main.dart` takes a `dart:io` HttpRequest and answers on its response.         |
| `dotnet10` | One `.csproj` class library for `net10.0` with a public static class `Function` and its `HandleAsync`, taking an `HttpContext` and returning a `Task<IResult>`. |

`orvano functions create` makes the function on the server and writes the runtime's starter into a new or empty folder (default `./<name>`; `--dir` picks another, `--no-template` writes nothing). Start from the starter rather than writing the files yourself:

```bash
orvano functions runtimes
orvano functions create hello --runtime node22
orvano functions deploy hello
```

`deploy` zips the folder, uploads it, prints the build log as it comes and exits `0` once the new deployment is active, `1` otherwise (`cli.build_failed`, or `cli.deploy_not_active`). `orvano functions build` builds without deploying. The CLI leaves out `.git`, `.orvano`, `node_modules`, `.dart_tool`, `build`, `bin` and `obj`. On Node the build runs `npm ci` (or `npm install`), your `build` script if any, then prunes dev dependencies, so put `orvano` in `package.json` when the function uses the SDK.

A build gets no secret and no environment of yours, reaches only the npm, pub and NuGet registries, has no C compiler, and stops at 10 minutes, 2048 MiB of memory or 2048 MiB of disk. A source is at most 100 MiB zipped and 256 MiB unpacked (`413` `function_build.source_too_large`).

```bash
orvano functions builds list hello
orvano functions builds logs hello bld_01jf... --follow
orvano functions rollback hello
orvano functions update hello --timeout 30 --memory 512 --concurrency 2
```

Rollback activates the deployment made before the active one, with no rebuild. Run limits default to 15 seconds, 256 MiB and 5 calls at once (ranges 1 to 300 seconds, 128 to 1024 MiB, 1 to 10); the server may set lower maxima.

## SDK calls

Call a function from your own server with a server key. A key holding `functions.write` passes every `invoke` rule:

<!-- sample: typescript/call-function.ts -->
```ts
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
```

What to take from it:

- `admin.function.invoke` takes the function's name and the request it should see: `method` (default `POST`), `path` (default `/`), `query`, `headers` and `body`. It answers the function's own `status`, `headers` and `body`, with `run_id`, `duration_ms` and `cold_start`, whatever status the function chose.
- A failure is a problem with a stable code, and when the call reached the function, the run ID in the `Orvano-Run` header. Read that run with `orvano functions runs get`.
- The browser SDK's function group has the same invoke method. A signed in user passes only when the function's `invoke` rule names them.

Inside the function, build an admin client from the call's own key to read and write data:

<!-- sample: typescript/function-calls-api.ts -->
```ts
// The code of a function (index.js on the node22 runtime, written here with its types) that reads a row with the
// short lived key Orvano hands to every call. The key acts like a server key of this project until the call ends,
// so add "orvano" to the function's package.json. Calls through ORVANO_API_URL leave the sandbox through Orvano's
// own route, never the internet.
import { createAdminClient } from "orvano/server";

export default async function handler(request: Request): Promise<Response> {
  const key = request.headers.get("orvano-key");
  const url = process.env.ORVANO_API_URL;
  const project = process.env.ORVANO_PROJECT_ID;
  if (!key || !url || !project) {
    return new Response("Not called by Orvano.", { status: 500 });
  }

  // Orvano-User-Id is set only when the caller sent a real access token; a caller cannot forge it.
  const userId = request.headers.get("orvano-user-id");
  if (!userId) {
    return Response.json({ error: "Sign in first." }, { status: 401 });
  }

  const orvano = createAdminClient({ url, project, apiKey: key });
  const profile = await orvano.row.get("default", "profiles", userId);

  // One JSON object per line becomes a structured log line with its level and fields.
  console.log(
    JSON.stringify({
      level: "info",
      message: "profile read",
      fields_count: Object.keys(profile).length,
    }),
  );
  return Response.json({ name: profile.name });
}
```

- Every call carries `Orvano-Key`, a key (`orf_`) that passes table rules and expires when the call can no longer run. Use it with `ORVANO_API_URL` and `ORVANO_PROJECT_ID` from the environment. Never return it, store it or log it.
- `Orvano-User-Id` and `Orvano-User-Labels` are set only from a verified access token, and Orvano strips every `Orvano-*` header the caller sent, so they cannot be forged. Since the key passes rules, check the user yourself before you read or write for them.
- One JSON object per line on stdout, with `level` and `message`, becomes a structured log line with fields.

A function that event and cron triggers call, and that skips a repeated event:

<!-- sample: typescript/function-trigger-handler.ts -->
```ts
// The code of a function (index.js on the node22 runtime, written here with its types) that an event trigger on
// user.created and a nightly cron trigger both call. Triggered calls arrive at least once, so it records each event
// ID in a "handled_events" table (one text column "id", unique) before it acts, and skips an ID it has seen.
import { createAdminClient } from "orvano/server";

type EventBody = {
  id: string;
  type: string;
  occurred_at: string;
  data: { user_id?: string; email?: string | null };
};

type CronBody = {
  trigger_id: string;
  cron: string;
  time_zone: string;
  fired_at: string;
};

export default async function handler(request: Request): Promise<Response> {
  const key = request.headers.get("orvano-key");
  const url = process.env.ORVANO_API_URL;
  const project = process.env.ORVANO_PROJECT_ID;
  if (!key || !url || !project) {
    return new Response("Not called by Orvano.", { status: 500 });
  }
  const orvano = createAdminClient({ url, project, apiKey: key });

  switch (request.headers.get("orvano-trigger")) {
    case "event": {
      const eventId = request.headers.get("orvano-event-id") ?? "";
      const event = (await request.json()) as EventBody;
      try {
        // A second delivery of the same event fails here on the unique id, so the welcome goes out once.
        await orvano.db.from("handled_events").insert({ id: eventId });
      } catch {
        return new Response(null, { status: 204 });
      }
      console.log(
        JSON.stringify({
          level: "info",
          message: "welcoming",
          type: event.type,
        }),
      );
      return new Response(null, { status: 204 });
    }
    case "cron": {
      const run = (await request.json()) as CronBody;
      console.log(
        JSON.stringify({
          level: "info",
          message: "nightly job",
          fired_at: run.fired_at,
        }),
      );
      return new Response(null, { status: 204 });
    }
    default:
      return new Response("Call me from a trigger.", { status: 400 });
  }
}
```

- Triggered calls are `POST /` with `Orvano-Trigger` set to `event` or `cron`. An event call carries the event's body and `Orvano-Event-Id`; a cron call carries `trigger_id`, `cron`, `time_zone` and `fired_at`.
- Calls arrive at least once, so record each `Orvano-Event-Id` under a unique column before acting, as the sample does with its `handled_events` table.

## Who may call

A function's `invoke` list uses the table rule principals: `any`, `guests`, `users`, `user:<id>` and `label:<label>`. A new function has an empty list, which only a server key with `functions.write`, a function's own key, an agent token holding `admin` and a member's test call pass. Anyone else gets `404` `function.not_found`, the same as for a function that does not exist.

Set the rule in `orvano.json` and apply it with a person's login, or ask the person to set **Who may call** in the console. Run with an agent token, apply leaves an `invoke` change for a person:

```json
{
  "version": 1,
  "functions": {
    "hello": {
      "runtime": "node22",
      "source": "functions/hello",
      "invoke": ["users"]
    }
  }
}
```

```bash
orvano plan
orvano apply --yes
```

Show the person the plan first; `--yes` stands for their answer, since the CLI cannot ask when you run it.

Apps call a function over plain HTTP on `https://orvano.example.com/fn/<project id>/<name>` and any path below it, or through the invoke method. A user sends their access token in `Authorization`; Orvano never reads a cookie there. Browsers may call `/fn` only from the origins of the project's `web` platforms.

## Secrets

Every run of every function in the project gets each secret as an environment variable of the same name, from its next call on. Values never come back: not in an answer, a log, an event or the CLI.

```bash
orvano secrets list
orvano secrets set STRIPE_KEY
orvano secrets set --env-file .env.production
```

`orvano secrets set NAME` with no value reads it from standard input, so ask the person to run it and paste the value there. Never put the value on the command line, in a file you write, or in `orvano.json` (its `secrets` section lists names only). Names match `^[A-Za-z_][A-Za-z0-9_]{0,127}$`; `PORT`, `HOME`, `PATH`, the proxy variables and anything starting with `ORVANO_` are reserved (`422` `secret.name_reserved`). A project holds at most 50 secrets, 48 KiB in all.

## Triggers

```bash
orvano functions triggers add welcome --event user.created
orvano functions triggers add report --cron "0 3 * * *" --time-zone Europe/Berlin --description "Nightly report"
orvano functions triggers list welcome
orvano functions triggers remove welcome trg_01jf...
```

Event patterns are the webhook ones, such as a type or a table's row events with a trailing `*`; a pattern that matches nothing answers `422` `function_trigger.event_pattern_invalid`. A trigger fires only for events after it was made. A function's own writes never fire its own triggers, and a chain of functions stops past 5 levels (`depth_exceeded`). A triggered call runs with the function key, past the `invoke` rule. Only an executor that was busy or away is retried; your own `timeout`, `crashed` or `5xx` is not.

## Runs and logs

```bash
orvano functions runs list hello --outcome timeout
orvano functions runs get hello run_01jf...
orvano functions invoke hello --path /orders --query draft=1 -d '{"sku":"mug"}'
orvano logs --function hello --since 15m
```

A run keeps its trigger, caller, outcome (`ok`, `timeout`, `out_of_memory`, `crashed` and others), status, duration and up to 64 KiB and 1,000 lines of output, for 7 days. It never keeps the path, query, body or header values. `orvano functions invoke` sends a member's test call and exits `1` when the function answers 400 or more.

## MCP tools

With the Orvano MCP server, an agent token with the functions read scope can call `list_function_runtimes`, `list_functions`, `list_function_builds`, `get_function_build_logs`, `list_function_deployments`, `list_function_runs`, `get_function_logs` (one run's lines), `list_function_triggers` and `list_secrets`. With the write scope it also has `create_function`, `set_secret`, `update_function_trigger` (on, off and description), `delete_function_trigger` and `invoke_function`, which answers `function.not_found` for a function closed to the token. `deploy_function` (inline files, at most 5 MiB), `activate_function_deployment`, `create_function_trigger`, pointing a trigger at new events or times, and opening an `invoke` rule change what runs, so a token without `admin` gets `403` `agent.approval_required`: ask the person to run `orvano functions deploy` instead. `delete_function` never deletes: it answers `pending_approval`, a person decides in the console within 24 hours, and you poll `list_pending_approvals`. Read more with `get_doc functions/calling-functions`, `get_doc functions/deployments-and-secrets` and `get_doc functions/triggers`.

## Common mistakes

- Putting a secret value in function code, a committed file, `orvano.json` or a command line. Values go only through `orvano secrets set` on standard input or `set_secret`, and never into app code.
- Expecting a secret during the build, for example in an install script. Builds never get one; read secrets when a call runs.
- Returning, storing or printing `Orvano-Key`, a user token or a secret. Redaction catches only values of 8 bytes or more as written, not encoded or split ones.
- Acting for a user without checking `Orvano-User-Id`. The function key passes table rules, so the function is the only guard.
- Leaving `invoke` empty and then calling the function from the app with a server key. Set `invoke` to the users who should call it; a server key never belongs in app code.
- Handling a triggered event twice. Triggers deliver at least once; dedupe on `Orvano-Event-Id`.
- Sending `Idempotency-Key` to a function and expecting Orvano to dedupe. It is passed to your function and not stored, so a retry runs again.
- Setting a cookie from a function on `/fn`. `Set-Cookie` and `Access-Control-*` headers are dropped; return data and let the app keep the session.
- Going past the caps: a 6 MiB request or answer body, the run's timeout (`504` `function_call.timeout`), memory (`502` `function_call.out_of_memory`) or concurrency (`503` `function_call.busy`, retry after `Retry-After`).
- Calling a host the sandbox does not allow. Functions reach the internet only through the egress proxy, never a private address; a refusal answers `403` with an `Orvano-Egress-Denied` header.

## Before you finish

- [ ] The function deploys and `orvano functions deploy` exited `0`, or the person deployed it.
- [ ] Its `invoke` rule names exactly the callers the app needs, and the app calls it with a user's token, never a server key.
- [ ] Every secret it reads is set (`orvano secrets list`), and no secret value, server key `ork_` or agent token `ora_` is in code, `orvano.json` or a committed file.
- [ ] Code that acts for a user checks `Orvano-User-Id`, and triggered code skips a repeated `Orvano-Event-Id`.
- [ ] A test call succeeds, and `orvano functions runs list` shows the run with the outcome you expect.
- [ ] Types were regenerated after any schema change the function relies on, and the app and the function both build.
