# 0040. Private alpha gate: rationale

## Context

Feature 41 is the gate that closes Phase 1 (M0 to M3). The scope's done line is four claims: on a fresh server a tagged release comes up with Compose; a todo app with sign in, one table with owner permissions and typed models runs against it through the SDKs; an agent adds a column through MCP; the known gaps are written down. Every feature it depends on is merged: the release pipeline (spec 0029), the rows API (0032), agent tokens (0033), MCP (0035), typed models (0036), the CLI (0031), transactions (0038) and the SQL console (0039).

Each of those features is proven in isolation by its own tests, mostly against the SDK test server (a provisioned Orvano started by a .NET tool on plain HTTP) or against a stack built from the checkout. None of them proves the thing a private alpha tester will actually do: take only the published pieces (the deploy bundle and images, the CLI from the GitHub Release, the `orvano` package from npm), put them on a server they rented, and build an app and let an agent change it. The joints between those pieces are exactly where a release breaks: a package that exports TypeScript source, a CLI archive that does not run, a bundle missing a setting, a certificate, a CORS origin, a sign up limit.

The latest release, `v0.3.0-alpha.2`, was cut before the rows API reached agents, before typed models, the CLI `types` command and MCP. The netcup VPS already runs an Orvano test instance and Appwrite behind one Caddy, so it is neither fresh nor safe to change. Creating a server, changing DNS, pushing a tag and approving a release are the maintainer's actions; an agent session may prepare them but not take them.

The run must also be repeatable: Phase 1 is closed once, but every later alpha release should be able to show the same path still works, and the agent build test in M7 (feature 80) will want an MCP harness of its own.

## Options considered

### Option 1: A manual checklist on the docs

A written checklist the maintainer follows by hand on a fresh server: the Install a release page, the console to claim and create a project, the CLI, the sample app with `npm install orvano@<version>`, and an editor's MCP client.

**Pros**:
- Exactly the tester's path, including the console, with no new code to maintain.
- No new workspace package or CI wiring.

**Cons**:
- Not repeatable in practice: an hour of clicking per release, so it will not be repeated.
- A pass is a claim, not evidence; nothing records what ran, which digests, which answers.
- Easy to skip a step (the owner rule check, the types comparison) without noticing.

### Option 2: A scripted gate run against a release, from the published artifacts (chosen)

`server-up.sh` on the fresh server does the Install a release steps; `gate.ts` on the maintainer's machine claims the server, uses the released CLI and the published npm package, runs the Next.js sample's `@gate` Playwright tests, drives MCP with the official TypeScript SDK client and writes a report. A local mode runs the same run against images, a bundle, a CLI and a package built from the checkout. A coding agent drives MCP once through the same client, recorded in the report.

**Pros**:
- Repeatable in minutes for every alpha release, and the same script proves the branch locally before any tag.
- Evidence: a report with each step, its duration and its answers, committed.
- Tests the published artifacts and their joints, not the workspace.

**Cons**:
- New code: a private package with a dependency on the MCP SDK, plus two shell scripts.
- Still needs a person for the server, DNS, tag and approval, so it cannot run in CI.
- The console is not exercised by the run (the console has its own Playwright suite).

### Option 3: The gate inside the release workflow

Extend the release workflow's `Fresh server check` job (a new GitHub runner per release) to run the whole gate on every tag with `http://localhost`.

**Pros**:
- Fully automatic on every release; a runner is a genuinely fresh machine.
- No VPS or DNS to pay for or manage.

**Cons**:
- Not a real server: no public DNS, no Let's Encrypt, no tester's network path; the done line's "fresh server" is the alpha tester's server.
- It runs after `Publish`, so a failure finds a release already public.
- Grows the release workflow (Node, Playwright, the CLI) right before the first gate; better added once the gate run is proven (follow up).

### Option 4: The SDK test server as the target

Point the existing SDK suites and the sample at a fresh server by writing a `.sdk-test-server.json` for it.

**Pros**:
- Reuses every existing integration test.

**Cons**:
- The suites need Mailpit, a server key with every scope, OIDC stubs and SMTP pointed at a local port, none of which a fresh server has; most tests would skip or fail for the wrong reasons.
- They run the workspace SDKs, not the published packages.

## Rationale

The gate exists to answer one question before strangers are invited: does the released thing work on a server nobody prepared, along the path a tester takes. Option 1 answers it once and leaves no evidence; Option 4 answers a different question (does the workspace work against a provisioned server), which CI already answers. Option 2 answers it with the published artifacts and leaves a report, and its local mode means everything except the server, DNS and tag is proven before the maintainer is asked for anything. Option 3 is the right end state but the wrong first step: it cannot prove a real domain and certificate, and it would put untested gate code into the one workflow that publishes. It is recorded as a follow up for the public beta.

The todo app is the Next.js sample's typed notes page rather than a new app. It already has password sign in, an owner ruled `notes` table (`title`, `done`), typed models through `createServerClient<Database>()` and a Playwright suite; a second app would duplicate it and drift. The gate copies the sample out of the repo and swaps the workspace dependency for the published package, which is exactly what tests the npm package's `dist` exports. The table moves into a committed migration file so a tester has a file to apply with `orvano migrate up`, and the types comparison ties the fresh server, the SDK test server and the committed types together.

The fresh server is a new VPS with its own DNS name, not the netcup box (live services, not fresh) and not a local VM (no public certificate). The release is a new `v0.3.0-alpha.3`, since alpha.2 lacks half of Phase 1. The MCP step uses the official TypeScript SDK client, the one most coding agents embed, so the run proves the Streamable HTTP transport through Caddy rather than hand written JSON. The scripted step is the repeatable proof; the recorded agent run (a coding agent choosing its own calls through `gate.ts mcp`) is the evidence that an agent, not a script, can do it. Spec 0035 planned that agent run and could not do it, so the gate closes that open item too. Known gaps go on a public docs page because that is where a tester looks before filing a bug, and the gate's findings feed it.

Local mode serves plain HTTP on `localhost` because the CLI (Native AOT .NET on macOS) trusts only the system store and has no option to trust Caddy's local authority; installing that root in the keychain would change the machine's security settings. HTTPS through Caddy is already proven by the smoke test, and the live run proves a public certificate.

## References

**Project sources**:
- `docs/scope/operations.md`, feature 41's done line; `docs/scope/index.md`, the three gates
- Spec 0029 (release pipeline, the bundle, `release-bundle.sh`, `release-stamp.sh`), `RELEASING.md`
- Spec 0035 (MCP, AC-14's planned headless agent run, not run), spec 0033 (agent tokens), spec 0036 (typed models, `orvano types`), spec 0031 (CLI, migration files, device code login), spec 0032 (rows), spec 0030 (rules), spec 0026 (sign up limits)
- `tools/Orvano.SdkTestServer/Provisioner.cs` (the `notes` table), `examples/next` (the typed notes page and its tests), `deploy/smoke-test.sh` (the claim and MCP calls)

**Practices & standards**:
- Test the artifact you ship, not the source it came from
- A gate is evidence: record what ran and what it answered

## Cross check (2026-12-09)

A read only pass on another model checked the draft against the code. It confirmed the CLI commands and flags, the audit filters, the setup token alphabet, the agent token routes and that the published npm package exports `dist`. It found twelve gaps, all applied: local mode needs `ORVANO_PUBLIC_URL=http://localhost` (else `Api:PublicUrl` fails validation) and the matching `Origin`; the claim needs `organization_name` and `Origin`; a failed live run needs a way back (chosen: `server-up.sh --reset`, which keeps "fresh" meaning no surviving volume, over a `--resume` that would let a half claimed server count); the CLI sign in is the HTTP mint plus `login --token`, isolated with `ORVANO_CONFIG_DIR`; the real CLI asset names and the rid map; local CLI builds need `-p:Version`; the sample's Playwright command uses `pnpm`, so the copy is edited; the bundle's limits stay on and the sign up budget is stated; the bundle unpack and `.env` details; the compose project name passed as `-p`; the exact audit query; the migration file shape and `migrate up --yes`; and the full prerequisites. Its nits were taken too: the setup token travels in an environment variable, digests come from a file, the admin email is fixed, and the `@gate` tests are named by title.
