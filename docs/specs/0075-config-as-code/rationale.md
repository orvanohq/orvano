# 0075. Config as code: rationale

## Context

The design spec promises that a project is fully described by `orvano.json` plus migration files, so people, the CLI and agents never drift apart (principle 3), and that `orvano plan` shows a diff and `orvano apply` executes it. Scope row 66 adds `orvano db pull` and a console export, and asks that the same files applied to a second project give the same setup.

By this feature every part of a project is already reachable through `/v1` `management` endpoints: tables through planned migrations (spec 0028) whose rules change only through `set_rules` (spec 0030); buckets (specs 0041, 0043); functions, builds, deployments, secrets and triggers (specs 0055, 0060, 0064); webhooks (spec 0057); email topics and templates (specs 0054, 0056); sign in methods, security settings and OAuth providers (specs 0022, 0026); platforms (spec 0012); room rules (spec 0044). Each change endpoint takes `Orvano-Dry-Run` and `Idempotency-Key`, checks a role, a scope or an agent mark, and writes its event and audit row.

Forces that shape the decision:

- **The API is the wall.** Every check lives in the endpoint; AGENTS.md forbids a second code path for a tool, and the whole platform leans on "anything a human can click, an agent or the CLI can also do".
- **Agents.** An agent never applies a destructive or rules change itself (specs 0033, 0061). Approvals exist for migrations, bucket deletes and function deletes only. Several sections (security settings, OAuth providers, platforms, the management email operations) carry no agent mark at all.
- **Secrets.** OAuth client secrets, Apple keys, SMTP passwords, function secret values and webhook signing secrets are write only or shown once. The file is meant for Git.
- **Tables.** Spec 0028 made the planned migration the only way a table changes; the server keeps every applied migration with its operations, and spec 0031 already matches files to applied migrations by description. Its rationale also notes that a declared schema cannot tell a rename from a drop and add.
- **Code.** A build's `source_sha256` is the hash of the tar the server writes, not of the zip the CLI sends, so the CLI cannot tell whether deployed code matches a folder.
- **The in process runner** (`InProcessApi`) carries exactly one agent token by design (`InProcessApiAllowListTests`); it is the MCP server's wall, not a general tool.
- **Parallel work.** The console is moving to Vite (spec 0074) while this is built; sites (feature 81) and CLI distribution (feature 73) run beside it.
- **The CLI** is Native AOT and references `Orvano.Wire` only.

## Options considered

### Option 1: plan and apply in the CLI over the existing endpoints; tables as the migration history (chosen)

`orvano.json` declares every section but tables; `orvano/migrations/` is the table history. The CLI reads the project with the ordinary list and get operations, diffs, checks each change with a dry run, and applies through the ordinary change operations in a fixed order. A pure builder in `Orvano.Wire` turns read answers into the file, for `pull` and the MCP resource.

- Pros: no new write path, so every role, scope, agent and approval check applies unchanged; no contract change; migrations reuse `db migrate up` and the server's own plans; the history makes `db pull` exact (renames and rules included) and makes a second project's tables identical; the builder is shared.
- Cons: apply is many requests, not one transaction, so a failure leaves a partial state (convergence and dry run checks soften it); the plan's quality depends on the CLI knowing every section's shape and key, so a new section means CLI work; the history only grows.

### Option 2: server side plan and apply (`project_config.plan` and `.apply`)

A new module takes the whole document, diffs it against the database state of every module, and applies in one job.

- Pros: one request; the server could hold a lock per project during apply; the console could use it directly.
- Cons: a second write path into every module, which either reaches across module boundaries (forbidden) or calls each module's endpoints in process (needing `InProcessApi` to carry sessions and CLI logins, widening the MCP wall); every agent and approval rule would be rebuilt in one place; large new surface for the pinned contract tests.

### Option 3: declared tables in `orvano.json`, diffed against `schema.get`

`orvano.json` holds the desired tables; plan diffs them against `schema.get` and writes generated operations to `orvano/migrations/`.

- Pros: one file says what the schema is; editing a column is editing JSON, like Prisma or Atlas.
- Cons: a rename is indistinguishable from a drop and an add, losing data unless the user adds hints; the generated files would be "pending" in every other project that reads the repo, fighting `db migrate up`; rules would need their own declared form beside `set_rules`; `db pull` would lose the history the server already keeps.

### Option 4: additive only config

Apply only creates and updates; it never deletes.

- Pros: no destructive change, so no confirmation or approval logic.
- Cons: the file cannot express a removal, so two projects drift whenever something is removed in one; "same setup" fails.

## Rationale

Option 1 follows from *the API is the wall* and *agents*: by sending the same requests a person or agent would send, plan and apply inherit every check, the agent cap and the approval queue with no new code on the server, and an agent's apply naturally stops where spec 0061 says it must. Option 2 would need either cross module reach or a wider in process runner, both refused by AGENTS.md's rules, for the single benefit of fewer round trips. Tables as history follows from *tables*: the server already keeps the exact operations, so pulling them is lossless and replaying them gives identical tables, while Option 3's declared schema would have to guess renames and would fight the existing migrate commands. Option 4 fails the row's own test.

The smaller calls follow the same forces. Opt in sections let a team adopt the file one area at a time and keep `pull`'s skipped sections out of trouble. Unmanaged left out fields keep server defaults out of the CLI. Environment references keep *secrets* out of Git while still letting a second project be configured in CI. Dry run checks before any change cost one request per change and turn most halfway failures into clean refusals. Function code deploys on first apply because "same setup" includes running code, and drift cannot be detected because of *code*. The console export waits for spec 0074 because the console is being rewritten, and is pinned to the C# builder by a shared fixture the way the realtime clients are pinned to `contract/realtime.yaml`.

Decisions the design spec did not settle, made here by recommendation (feature sessions run autonomously, so each records its pick and runner up):

- Matching webhooks by URL (runner up: a new `name` field on webhooks, a server change for little gain).
- `bucket:<name>` confirmation for bucket deletes (runner up: `--yes` only; a bucket delete loses files the way a drop loses rows).
- `--set-secrets` to resend env secrets to a configured provider (runner up: always resend, which makes every plan show a change).
- Exit `10` with `cli.person_required` when an agent leaves person changes (runner up: exit `4`, which reads as "you may not" rather than "a person finishes this").
- `pull` also runs `db pull` (runner up: two separate steps a user can forget).
- A hand written JSON Schema that the reader runs itself (runner up: a schema generated from typed records, which still needs a second reader to report every problem with its path, so the two could drift).
- `function:<name>`, `topic:<key>` and `oauth:<provider>` confirmations beside `bucket:<name>` (runner up: `--yes` only; each delete loses something a person cannot recreate from the file: builds and runs, opt outs, users' sign ins).
- A pending migration approval stops the whole apply (runner up: run the later steps anyway, which can create triggers and file links on tables that do not exist yet).

## Cross check

The spec was cross checked on another model (Sonnet) against `contract/openapi.json`, spec 0031 and the migration rules. Applied: `null` only on nullable fields and "a removed field keeps its value" (checked: the server refuses `null` for non nullable fields); a required to create column; `source` as local only with path rules; exact webhook URL and cron compares (checked: both are stored as sent); trigger `time_zone` defaulting to `UTC` (checked); agent notes (the marks exist, the CLI declines on purpose; a `403` check becomes a person change, since triggers need `admin`; a create's answer decides whether a rules part is real person work; approvals are one per target and token on the server, checked); a pending migration approval stops apply in both ACs; the exit code and code list and the `cli.config_invalid` name clash (renamed `cli.orvano_json_invalid`); the resolved webhook URL hash in the digest; confirmations for function, topic and OAuth provider deletes; the secrets exception and what a missing secret does; OAuth first save fields; `*` as an ordinary room rule; sorted set lists in the export; security limits merged per name (checked); strictly increasing pulled file names; why drift blocks apply only when `database` is managed; a read concurrency bound; output scrubbing of URLs and refused checks; no apply lock (documented).

Declined, with reasons: a re-read before every update and delete (it doubles the requests, and the window inside one run is seconds; `apply --plan` covers review time); detecting edited migration files (the stored operations hold fields a hand written file leaves out, so a fair compare needs its own rule; a follow-up); dropping `--set-secrets` and the digest (both small, and each closes a real hole).
