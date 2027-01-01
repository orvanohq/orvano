# 0075. Config as code: `orvano.json` plus the migration history, planned and applied by the CLI over the existing endpoints

**Date**: 2026-12-14
**Status**: Accepted

> Amended 2026-12-30 by [spec 0104](../0104-first-app-fixes/index.md): AC-14: not interactive, `apply` needs `--yes` for every plan in which this caller changes something, not only for a delete or an approval request. The plan shows what each migration file changes, and its document gains `migrations.pending[].changes` and `migrations.closed_tables`. The digest is unchanged.

> Amended 2027-01-01: AC-1: a function `source` is compared with the project root by the places both really name, with the links at every part of both paths followed.
>
> Amended 2027-01-01: AC-1: two webhooks whose URLs are the same once the environment is read are refused like two written the same. AC-10 and AC-19: a change that waits for a create a person has to make is that person's too, and an agent's apply leaves an unchecked change the server answers `403` for a person and goes on. AC-12: the hash is of the bytes the plan read. AC-20: a deploy whose deployment is not active stops apply. AC-23 and AC-24: a `null` inside a `default` is part of the value and stays.

## Summary

A project's setup lives in two places in your repo: `orvano.json` (auth settings, platforms, buckets, room rules, email topics and templates, functions with their triggers, secret names and webhooks) and `orvano/migrations/` (the tables, as the full history of planned migrations). `orvano plan` reads both, reads the linked project through the ordinary `/v1` endpoints, and shows what would change; `orvano apply` makes those changes in a fixed order through the same endpoints, so every role, scope, agent and approval check of the API still applies. `orvano pull` and `orvano db pull` turn a project made by clicking into those files, and applying them to an empty project gives the same setup. No secret value is ever in the file, and an agent token never deletes anything or changes a rule itself: it asks for an approval or leaves the change for a person.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Requirements

**User stories**:
- As a developer, I want my project's buckets, functions, webhooks, email topics, sign in settings and tables described by files in Git, so that a review shows every change and nothing lives only in someone's clicks.
- As a developer with `myapp-dev` and `myapp-prod`, I want to apply the same files to both and get the same setup, so that production never drifts from what I tested.
- As a developer who built a project in the console, I want one command that writes it into files, so that I can start versioning it today.
- As a CI pipeline, I want `orvano plan --check` to fail when the project and the files differ, and `orvano apply --plan <file>` to apply exactly what a reviewer saw, so that drift and surprises are caught.
- As a coding agent, I want to change the files and run `orvano plan` and `orvano apply` with JSON output, so that I can set up a backend myself, while deletes and rule changes wait for a person.
- As an operator, I want no secret, key or token in `orvano.json`, ever, so that committing it is safe.

**Acceptance criteria**:

*The file*

- **AC-1** (format): `orvano.json` sits in the project root (spec 0031's `ProjectRoot`, beside `.orvano/` and `orvano/`). It is one JSON object, read as UTF-8, at most 1 MiB, with no comments and no trailing commas: `version` (required, the number `1`), `$schema` (optional string), and the optional sections of *File format*. The reader (`ConfigFile.Read`) refuses a member name that repeats in one object, a member the format does not have (anywhere, at any depth), a value of the wrong type, a map key that does not match its grammar, a list entry that repeats a key (two webhooks with one URL, two platforms with one type and identifier, two triggers with one identity, a secret name twice) a string in any value that looks like a secret (AC-3), and a function `source` that is absolute, holds a `..` segment, or (once the links at every part of it and of the root are resolved) points outside the project root or at something that is not a folder. Every problem is reported at once (at most 50), each with its JSON path such as `storage.buckets.avatars.max_file_size` and a sentence, as exit `2` `cli.orvano_json_invalid`. A missing file is exit `5` `cli.file_not_found` with the hint "Run orvano pull to write one from the project, or create it by hand." Two webhooks whose URLs are the same only once the environment is read (AC-17) are refused the same way when the plan is worked out, naming both entries and never the URL. Nothing is sent before the file and the migration files read cleanly.
- **AC-2** (managed parts): a section, collection or settings object left out of the file is not managed: plan and apply never read or change it, and plan lists it under `unmanaged`. A collection that is present is managed whole: an entry the project has and the file does not list is deleted. Inside an entry or a settings object, a field left out is not managed: a create takes the server's default and later plans leave the field alone. A field removed from the file keeps its current value. Only the fields the format marks nullable (every `description`, a template's `html`) take `null`, which clears them; the schema refuses `null` anywhere else, since the server refuses it too (a bucket's size, a function's limits). A create needs the fields *File format* marks required to create; a create missing one is refused when the plan is worked out, as exit `2` `cli.orvano_json_invalid` with its path, before any request. The one exception to "managed whole" is `secrets`: an unlisted secret is shown, never deleted (AC-9).
- **AC-3** (no secrets): the file never holds a secret value. An OAuth provider's `client_secret` and `apple_private_key` are only `{"env": "<NAME>"}` (a string there is refused: "Put the value in an environment variable and write {\"env\": \"NAME\"}."); a webhook `url` is a string or `{"env": "<NAME>"}`; function secrets are names only. `<NAME>` matches `^[A-Za-z_][A-Za-z0-9_]{0,127}$`. As a second wall, any string value anywhere in the file that holds one of Orvano's secret prefixes followed by 16 or more token characters (the list `McpRedaction` uses, equal to `CredentialPatterns.Prefixes`), a JWT shaped value or a URL with a password in its user info is refused with "This looks like a secret. Keep secrets out of orvano.json." The refusal never echoes the value.
- **AC-4** (JSON Schema): the format is one hand written JSON Schema (draft 2020-12, `$id` `https://orvano.dev/schema/orvano.json`), `Orvano.Wire/Config/orvano.schema.json`, embedded in Wire, with a description on every property, `additionalProperties: false` on every object, the key grammars as `propertyNames` patterns and the runtimes as an enum. The reader validates the file against this very schema (`ConfigSchema`, a validator of the keywords the schema uses: `type`, `properties`, `required`, `additionalProperties`, `propertyNames`, `items`, `enum`, `const`, `pattern`, `minLength`, `maxLength`, `minimum`, `maximum`, `minItems`, `maxItems`, `oneOf`, `$ref` to `$defs`), so the reader and the schema cannot disagree; a test fails when the schema uses any other keyword. `contract export` copies the schema to `contract/orvano.schema.json` and `--check` fails when it differs; the docs site serves the same bytes at `/schema/orvano.json`. A test runs every file in `tools/fixtures/config/valid/` and `tools/fixtures/config/invalid/` (each invalid file names the paths it must be refused at) through the reader, and a test checks that the schema's runtimes equal `FunctionRuntimes`; `website/samples/cli/config/orvano.json` is in the valid set.

*Reading the project*

- **AC-5** (reads): `ConfigReads` (`Orvano.Wire/Config/`) lists the reads for each section (*Reads*); every list is walked to its last page with `limit=100`, and template bodies and function triggers are read per entry, at most 4 reads at a time. `orvano plan` and `orvano apply` read only the managed sections; `orvano pull` reads all. A read that answers `401` stops the command (exit `3`). For a person, any other refusal of a managed section stops it too (its exit code and the server's problem). For an agent token, a section whose read answers `403` (`auth.scope_required`, `agent_token.not_allowed`, any `403`) is skipped: plan and apply list it under `skipped` with the code, its changes count as work for a person (AC-19), and pull leaves it out and lists it.
- **AC-6** (export): `ConfigExport.Build(answers)` (`Orvano.Wire/Config/`, pure, no I/O) turns the read answers into the document `orvano pull` writes. It writes every field the format has for every entry (so the document applied elsewhere gives the same values), sections in *File format* order, map keys sorted by ordinal, and lists in a fixed order (platforms by type then identifier, webhooks by URL, triggers by kind then cron or events, secret names, and every list compared as a set (*Diff rules*) sorted by ordinal, so two projects with the same setup give the same bytes). `source` is local only: the server does not know where code came from, so the export never writes it. It drops what the server owns (IDs, timestamps, counts, `variables`, `topic_only`, `callback_url`, `configured`, `has_secret`, builds, deployments, `next_run_at`, `last_run`, `dropped_firings`, `last_delivery`, `failing_since`, `disabled_reason`). An unconfigured OAuth provider is left out; a configured one gets `client_secret: {"env": "GOOGLE_CLIENT_SECRET"}` or `apple_private_key: {"env": "APPLE_PRIVATE_KEY"}`. A webhook URL with user info or a query is written as `{"env": "WEBHOOK_URL_<n>"}` (n from 1, in webhook order), never as text. `database` is written as `{"migrations": "orvano/migrations"}`. The same answers always give the same bytes (`ConfigFile.Write`: two space indent, `\n` line ends, one trailing newline).

*Plan*

- **AC-7** (plan): `orvano plan` reads the file, the migration files and the managed sections of the linked project (spec 0031's project rules: `--project`, `ORVANO_PROJECT`, the link file), works out the changes (*Diff rules*), checks them (AC-10), and prints the plan (*Plan document*): in text one line per change (`+` create, `~` update with each field `from → to`, `-` delete, `>` deploy, `?` approval request), the migrations, the secrets, then a count line; with `--json` the plan document. It changes nothing on the server and writes no file (except `--out`, AC-12). Its exit code is `0` whatever the plan holds, unless `--check` (AC-11) or a refused check (AC-10).
- **AC-8** (migrations in the plan): the `database` section, when present, manages the tables through `orvano/migrations/` exactly as `db migrate up` does (spec 0031 with AC-23): the pending files (with their operation counts), and the applied migrations no file matches as `not_in_files` (each with `id`, `description`, `applied_at`). When there are pending files, the plan holds no bucket create, and the pending operations number at most 500, the plan runs spec 0031's check (one dry run plan of every pending operation, sent with no `Idempotency-Key`) and shows its SQL count, warnings and the names that need `--confirm`; otherwise it says each file is checked when it is applied. An applied migration not in the files is drift: plan says "run orvano db pull to add it to your files".
- **AC-9** (secrets in the plan): `secrets` lists names the project must have. A listed name the project lacks is `missing` (the line names `orvano secrets set <NAME>`); a name the project has and the file does not list is `unlisted` and shown, never deleted. Neither is a change apply makes.
- **AC-10** (checks): before showing the plan, every create, update, delete and approval request that the caller makes itself (`who: you`) and that does not depend on another change in the plan (a trigger or deploy of a function the plan creates) is sent once with `Orvano-Dry-Run: true` (and a fresh `Idempotency-Key`, as every change the CLI sends), in plan order; it is marked `checked: true`, a dependent one `checked: false`. When any check is refused, the plan still prints with each refused change carrying the server's `code`, `detail`, `hint` and field `errors`, and the command exits `6` `cli.plan_invalid` (or the refusal's own class when every refusal is `401`, `403` or `404`, the first such class). Changes marked `person` or `approval` for an agent are not checked. For an agent token, a `you` change whose check answers `403` (a trigger, which needs the `admin` scope, spec 0064; a scope the token lacks) becomes a `person` change instead of a refusal. So does every change that waits for it: the triggers and the deploy of a function a person has to create; the migration files of a database a person has to create are left out of this run, and the plan says how many wait.
- **AC-11** (drift): `orvano plan --check` exits `7` `cli.drift_detected` when the plan holds any change, pending file, migration not in the files or missing secret, with the counts in the hint; `0` when it holds none. Unmanaged parts and unlisted secrets never count.
- **AC-12** (saved plan): `orvano plan --out <file>` also writes the plan document (as `--json` prints it) to `<file>` through a temporary file and a rename, refusing a folder (`cli.input_invalid`). The document carries `digest`: the SHA-256, as `sha256:<hex>`, of the canonical JSON (sorted keys, no spaces) of the project ID, the changes (without `checked` and the check results), the pending files with a hash of each file's bytes (the same bytes its operations were read from), the migrations not in the files, and for each webhook URL read from the environment the SHA-256 of the resolved URL (never the URL; no other secret value is hashed).

*Apply*

- **AC-13** (apply): `orvano apply` works out the plan as AC-7 to AC-10 do (a refused check stops it with `cli.plan_invalid` before any change; drift of AC-16 stops it), prints it, asks for confirmation (AC-14), then makes the changes one at a time in *Order*, each a request to its endpoint with a fresh `Idempotency-Key` reused by its retries (spec 0031, AC-18). Progress goes to stderr ("Creating bucket avatars..."), the result to stdout (*Apply result*). It stops at the first failure: the error prints with its exit code, preceded by "Done before this failure: <changes>" and "Not done: <changes>". From 2027-01-01 a run with `--json` that stops after its first change began says the same in the error object: `applied` lists what ran, in order (a change as `{change, action, section, key}`, a migration file as in the result), and `left` what did not (the same change fields with `who`, or `{file}`). Running `orvano apply` again works out a fresh plan from what the project now holds, so it finishes the rest and repeats nothing (every step is a change from the project's current state to the file's). A plan with no change and no pending file prints "Nothing to apply." and exits `0`; missing secrets are listed as a notice and in the result, and never change the exit code of `apply` (only `plan --check` counts them, AC-11). Apply works out its plan from reads made in the same run, so the window for someone else's change is the seconds the run takes; `apply --plan` closes the longer window between review and apply (AC-21).
- **AC-14** (confirmation): interactive, apply shows the plan and asks "Apply these changes to <project>? [y/N]"; anything but `y` or `yes` stops with `cli.interrupted` and nothing changed. Before that, every name the plan needs confirmed (table and column drops, spec 0031; `bucket:<name>` for each bucket delete, since its files go with it; `function:<name>` for each function delete, since its builds, runs and triggers go with it; `topic:<key>` for each topic delete, since its subscriptions and opt outs go with it; `oauth:<provider>` for each OAuth provider delete, since its users can no longer sign in with it) is asked for by typing it, as `db migrate up` does. Non interactive (spec 0031, AC-9), a plan with any delete or approval request needs `--yes`, and every name needs `--confirm <name>`; a missing one exits `8` `cli.confirmation_required`, whose hint is the exact command to run again. A plan with no delete, no approval request and no name to confirm applies without `--yes`.
- **AC-15** (migrations in apply): the migration step runs the pending files as `db migrate up` does (spec 0031, AC-17), with `--reason` passed to each apply. A name a file's own plan asks to confirm that names a table created by an earlier file in this same run (worked out locally over the pending files in order, as `MigrationFiles.LocalConfirm` does over one file) is confirmed without asking; every other name needs AC-14's confirmation. When a file's apply answers `pending_approval` (an agent's destructive or rules plan, spec 0061), apply stops there on purpose, keeps the plan for the person, makes no later change (later steps may depend on those tables: file columns, event triggers on them) and exits `10` `cli.approval_pending` with the approval. A plan a failed run left `planned` is discarded by that run, as spec 0031 does, or expires.
- **AC-16** (drift stops apply): when the `database` section is managed and the project has applied migrations no file matches, apply exits `7` `cli.migrations_not_in_files` before any change, listing them, with the hint "Run orvano db pull to add them to your files, then plan again." This holds only when `database` is in the file: a file that leaves it out (a CI file that manages buckets only) is never blocked. The block is on purpose: applying files over a history the files do not know could plan a create of a table that exists or miss a drop someone made.
- **AC-17** (environment secrets): a value written `{"env": "<NAME>"}` is read from the environment when the plan is worked out and never printed, logged, put in a plan document, a `--out` file or an error (the plan shows `env:<NAME>`). A webhook URL from the environment is resolved at plan time; its variable unset or empty exits `2` `cli.env_missing` naming the variable, before any change. An OAuth provider the project has not configured needs its secret variable (else `cli.env_missing`); a configured one (`has_secret: true`) gets its secret sent only with `--set-secrets`, and then only when the variable is set, shown as a change `client_secret: env:<NAME>`. A secret cannot be read back, so with `--set-secrets` that change shows on every run. A provider the project has not configured needs every credential its first save needs (Google: `client_id`, `client_secret`; Apple: `client_id`, `apple_team_id`, `apple_key_id`, `apple_private_key`), else `cli.orvano_json_invalid` naming the path.
- **AC-18** (webhook secrets): a webhook apply creates answers its signing secret once; apply never prints, stores or logs it. The result lists each created webhook's `id` and URL, and the text says "Webhook <id> was created with a new signing secret. Run orvano webhooks rotate-secret <id> to get a secret you can see." For an agent token that line names a person, since rotating is theirs.
- **AC-19** (agent tokens): with an agent token (spec 0033), each change carries `who` by *Who applies*: `you` (the agent makes it), `approval` (a bucket or function delete, sent as `bucket.request_delete` or `function.request_delete` with `--reason`) or `person` (every other delete, every rules change and every section no agent mark reaches). Apply makes the `you` changes, sends the `approval` requests (each `pending_approval` listed in the result), makes no `person` change, and lists the rest. When the server answers `403` to a `you` change no check could try before (a trigger or deploy of a function the plan creates, every deploy), apply adds it to `left` with `who: person` and goes on with the next change. It exits `10` `cli.approval_pending` when it requested any approval, else `10` `cli.person_required` when any `person` change or skipped section remains, else `0`. A bucket or function create that holds a rules part (`rules`, `public`, `invoke`) is sent without it; the create's answer is then compared with the file, and only a part that really differs becomes a `person` update (a pulled bucket's `public: false` and empty rule lists equal what a create makes, so they cost nothing). A pending migration approval stops apply at the migration step (AC-15), so the `you` changes after it wait for the next run. The server keeps one pending approval per target and token (spec 0061), so running apply again while one waits sends the same request and gets the same approval back. Trigger deletes, webhook deletes and room rules carry agent marks in the API; the CLI leaves them for a person on purpose (an agent never deletes or changes a rule itself), not because the API forbids them. With a CLI login, every change is `who: you`.
- **AC-20** (function code): a function with `source` (a folder path relative to the project root) is deployed by apply when the function is created by this plan or has no active deployment, or for every function with a `source` when `--deploy` is given: the folder is packed by `SourceZip` (spec 0055), uploaded as a build with `deploy=true`, and its log followed until it ends, as `orvano functions deploy` does. A build that fails stops apply with exit `1` `cli.build_failed`, and one that succeeds without an active deployment (a newer one is active, or the function holds the most it may) with exit `1` `cli.deploy_not_active`. Plan shows each as `> deploy functions/<name> (<folder>)`. A `source` folder that does not exist is exit `5` `cli.file_not_found` before any change.
- **AC-21** (saved plan apply): `orvano apply --plan <file>` reads a plan document written by `--out`, works out the plan again, and exits `7` `cli.plan_stale` (hint: "Run orvano plan again and review it.") before any change when the project ID or the digest differs; otherwise it applies with the confirmations of AC-14 (`--yes` and `--confirm` still apply in non interactive runs).
- **AC-22** (dry run): `orvano apply --dry-run` works out and prints the plan (AC-7 to AC-10, every change checked by dry run) with `"dry_run": true`, asks nothing and changes nothing, and lists the names the real run would need confirmed; it exits `0` when every check passed, else as AC-10.

*Pull*

- **AC-23** (migration files): a migration file may hold `description` beside `operations`: a string of 1 to 200 characters, or `null`. `db migrate up` and `orvano apply` plan a file with its `description` when the field is present, else with the file's name without `.json` (as before). `MigrationFiles.Match` pairs files and applied migrations by that effective description, the k-th file (in name order) with the k-th applied migration (in applied order) of the same description; a file whose `description` is `null` pairs with an applied migration whose description is `null` and whose operations equal the file's (both compared with every `null` member removed, except inside a `default`). Everything else keeps spec 0031's rules.
- **AC-24** (`db pull`): `orvano db pull` reads every applied migration (`migration.list` with `status=applied`, every page) and writes each one no file matches as `orvano/migrations/<applied_at, UTC, yyyyMMddHHmmss>_<slug>.json` with its operations (every `null` member removed, except inside a `default`, where a `null` is part of the value) and, when its description is not the file's name without `.json`, `description` (the server's text, `null` included). `<slug>` is the description lowercased, each run of other characters than `a-z` and `0-9` turned into `_`, trimmed of `_`, cut to 40 characters and trimmed again; empty or `null` gives `pulled`. When an applied time is not later than the one before it in applied order (two migrations in one second), it is moved one second past it, so file names sort in applied order, which pairing needs. A name already taken gets `_2`, `_3`, and so on before `.json`. The server keeps a description at 1 to 200 characters or `null`, the same rule AC-23 has, so it is written unchanged. It writes each file through a temporary file and a rename, prints each path, and with `--dry-run` writes nothing and lists what it would write. Afterwards `db migrate status` shows every migration applied and no migration only on the server. With `--json` it prints `{"written": [{"file", "migration_id", "description"}], "dry_run"}`.
- **AC-25** (`pull`): `orvano pull [--force]` reads every section (AC-5), builds the document (AC-6) and writes `orvano.json` (through a temporary file and a rename), then runs `db pull`. An existing `orvano.json` is replaced only after the interactive question "Replace orvano.json? [y/N]" or with `--force`; non interactive without `--force` it exits `7` `cli.file_exists` and writes nothing. It prints each skipped section (AC-5), each environment variable a value now comes from ("Set GOOGLE_CLIENT_SECRET before you apply these files to another project."), and "Function code is not pulled: add source to each function to deploy it with orvano apply." when the document has functions. `--dry-run` prints the document and writes nothing. With `--json` it prints `{"file", "written", "skipped", "env", "migrations": <db pull result>, "dry_run"}`.

*Same setup*

- **AC-26** (round trip): for a project A with at least one of every section entry (a bucket with rules, a room rule, a topic, a template, a function with a cron and an event trigger and a source, a secret, a webhook with and without an environment URL, a Google provider, a platform, changed sign in methods and security settings, and three migrations, one made through the console's endpoints with no file), `orvano pull` against A, then `source` added by hand to the pulled function (the export never writes it, AC-6), then `orvano apply --yes` (and its `--confirm` names, if any) against a new empty project B with the needed variables set, then `orvano plan --check` against B exits `0`, and `orvano pull --force` against B writes `orvano.json` and migration files byte for byte equal to A's (the pulled migration file names aside, which carry B's apply times, and checked by content). A second `orvano apply` against B makes no request but reads.

*MCP*

- **AC-27** (one model): the MCP resource `orvano://project/config` (spec 0069) answers `{"format": "orvano.config/1", "note", "project", "config", "omitted"}`: `config` is `ConfigExport.Build` over the same reads, made in process as the agent (as spec 0069 makes them), under the resource's deadline and size cap; `omitted` lists the skipped sections as before. Webhook URLs keep spec 0069's cut to their origin and the document keeps `McpRedaction`; `note` says the document is in `orvano.json`'s format and that `orvano pull` writes the file. The `orvano.config/preview` builder (`McpProjectConfig`) is removed.

*Rules and docs*

- **AC-28** (CLI rules): `plan`, `apply`, `pull` and `db pull` follow spec 0031: `--json` puts one JSON document on stdout and errors as one JSON object on stderr; `--dry-run` changes nothing; non interactive mode never prompts; exit codes are the fixed classes; the new codes (`cli.orvano_json_invalid` 2, `cli.plan_invalid` 6, `cli.drift_detected` 7, `cli.plan_stale` 7, `cli.migrations_not_in_files` 7, `cli.env_missing` 2, `cli.file_exists` 7, `cli.config_ambiguous` 7, `cli.person_required` 10) are on `/docs/cli/reference/`, beside the existing ones these commands reuse (`cli.file_not_found` 5, `cli.input_invalid` 6, `cli.build_failed` 1, `cli.approval_pending` 10, `cli.confirmation_required` 8). `cli.orvano_json_invalid` is not spec 0031's `cli.config_invalid`, which is the CLI's own settings file. Every webhook URL these commands print (text, JSON, plan document, errors) has its user info dropped and its query replaced by `?redacted`, and every refused check's `detail`, `hint` and field errors pass through `ConfigSecrets` before they print. Each is a hand written command recorded in the CLI tree test (`GeneratedTreeTests`). No command of this spec writes a token, key or secret value to stdout, stderr, a file or an error (a test runs every command over a project holding each kind and searches the output).
- **AC-29** (docs): the docs site gains `/docs/cli/config-as-code/` (in the CLI sidebar group after "Quickstart"): the file, every section with an example, what is managed, the order, plan, apply, `--check` in CI, saved plans, pull, agents and approvals, and the secret rules. Its sample `website/samples/cli/config/orvano.json` is valid by both the reader and the schema (AC-4) and parsed by the CLI tests; `/docs/cli/reference/` gains the commands and codes; the design spec, spec 0028, spec 0031, spec 0069 and the specs in *Where this spec changes earlier documents* are amended.

## Decision

**Chosen option**: Option 1, plan and apply in the CLI over the existing endpoints, with the tables as the migration history in `orvano/migrations/` and everything else declared in `orvano.json`. One shared builder in `Orvano.Wire/Config/` turns the project's read answers into the file, so `orvano pull`, the MCP resource and (later) the console export write the same document.

**Implementation skills**: `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`, the CLI and the Wire config types stay trim and AOT safe) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`, the round trip against a real Orvano)

Decisions fixed here (reasons in `rationale.md`):
- **No server plan endpoint.** Every resource already has typed endpoints with dry runs, idempotency keys and every role, scope, agent and approval check; a server side plan would be a second write path. Tables already have server side plans (spec 0028). Runner up: a `project_config.plan|apply` pair in a new module.
- **No new server operation at all.** Reading the project needs only the existing list and get operations, so this feature adds nothing to the contract but the JSON Schema file. Runner up: `GET /v1/project/config` built in process, which would need `InProcessApi` to carry sessions and CLI logins (it carries agent tokens only, on purpose).
- **Tables are the migration history, not a declared schema.** Every table change already goes through a planned migration whose operations the server keeps, so the history is exact (renames and rules included) and `db pull` is lossless. Runner up: tables declared in `orvano.json` and diffed against `schema.get` into new operations, which cannot tell a rename from a drop and add.
- **Sections are opt in; collections in a present section are managed whole.** A file can manage only buckets without touching the rest; within buckets, an unlisted bucket is deleted. Runner up: never delete (additive only), which cannot express a removal.
- **A field left out is not managed.** Defaults stay the server's, and an Orvano upgrade that changes a default does not show as drift. `pull` writes every field, so pulled files are exact. Runner up: a left out field means the default, which needs the CLI to know every default.
- **Keys**: buckets by name, functions by name, topics and templates by key, room rules by prefix, OAuth providers by name, platforms by type and identifier, webhooks by URL, triggers by their identity (kind with events, or cron with time zone), secrets by name. A changed key is a delete and a create. Runner up: a `name` field on webhooks and triggers, which the API does not have.
- **Function code deploys on first apply.** A function with `source` deploys when it has no active deployment (or with `--deploy`), so a second project gets running code; later code changes go through `orvano functions deploy` or `--deploy`. The server's `source_sha256` hashes its own tar, so code drift cannot be compared. Runner up: code left out of config entirely.
- **Agents**: an agent token never deletes and never changes a rule itself (the line spec 0033 and spec 0061 draw). Bucket and function deletes become approval requests; every other delete, rules change and section without an agent mark is left for a person, and so is a change whose dry run check answers `403` (a trigger needs `admin`); the agent's apply ends with exit `10`. Runner up: refuse the whole apply when any such change is in the plan, which blocks an agent's safe changes.
- **Checks by dry run** before anything changes, so a bad value stops apply before the first request. Runner up: rely on the reader only, and let a server refusal stop apply halfway.
- **`pull` writes secrets as environment references** with fixed names, and a webhook URL with user info or a query as one too. Runner up: leave providers and such webhooks out, which breaks the round trip.
- **The JSON Schema is hand written and is the reader.** One schema file in Wire, validated by a small validator of the keywords it uses, so what the schema says and what the reader accepts are the same thing, and every problem is reported at once with its path; `contract export` copies it into `contract/` and the docs site serves it. Runner up: generating it from typed records, which still needs a second reader for paths and every problem at once, so the two could drift.
- **The console export is a follow-up** behind the Vite migration (spec 0074): a TypeScript port of `ConfigExport.Build` over `@orvano/management`, pinned to the C# builder by the shared fixture `tools/fixtures/config/export/`. Runner up: a server operation, refused above.

## Feature design

### Where this spec changes earlier documents

| Document | Today | After this spec |
|---|---|---|
| `docs/design/spec.md`, Config as code | `orvano.json` "declares tables, buckets, functions, sites, webhooks, messaging topics and auth settings"; the console can export it | Tables are the migration history in `orvano/migrations/`; `orvano.json` declares auth settings, platforms, buckets, room rules, email topics and templates, functions with triggers, secret names and webhooks (sites with feature 81); the JSON Schema is at `https://orvano.dev/schema/orvano.json`; `orvano pull` writes it and the console export follows the Vite console |
| `docs/design/spec.md`, CLI table | `orvano plan` / `orvano apply`; `orvano db pull` | Adds `orvano pull`; `plan --check`, `--out`, `apply --plan` |
| Spec 0028, line 8 and handoff row 36 | `orvano plan` diffs `orvano.json` against `schema.get` into operations | `orvano plan` and `apply` run the migration files as `db migrate up` does; `orvano db pull` writes the applied history into files (spec 0075) |
| Spec 0031, *Files* and AC-16, AC-17 | A file holds exactly `operations`; matched by the file's name; a drop of a table an earlier file created needs `--confirm` | A file may hold `description` (AC-23); pairs by effective description in order, `null` descriptions by operations; such a drop is confirmed without asking (AC-15); handoff row 66 done |
| Spec 0031, AC-8 and *CLI error codes* | Codes up to `cli.interrupted`; exit `10` from spec 0061 | Adds this spec's codes with their exit codes (AC-28) |
| Spec 0069, *Config document* and the follow-up | `orvano.config/preview` from `McpProjectConfig` | `orvano.config/1` from `ConfigExport.Build` (AC-27) |
| Spec 0070, Follow-up | "Feature 66 reuses the runtime's request builder" | Done another way: apply sends typed bodies through `ApiClient`; the generated runtime stays per command |
| Specs 0041, 0054, 0056, 0064, 0012 | Buckets, topics, templates, triggers and platforms "in `orvano.json`" with feature 66 | Done; the Settings page export of spec 0012 is the console follow-up |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Wire/Config/` | `orvano.schema.json` (embedded, AC-4), `ConfigSchema` (the schema and its validator, every problem with its path), `ConfigSections` (each section's key, fields, set fields and reads, *Reads*), `ConfigExport` (AC-6), `ConfigSecrets` (AC-3's second wall and the output scrub). The document is a `JsonObject` throughout, so nothing needs reflection |
| `server/src/Orvano.Infrastructure/Api/Contract/` (contract export) | Copies the embedded schema to `contract/orvano.schema.json`; `--check` compares it |
| `contract/orvano.schema.json` | Copied from Wire, committed |
| `cli/Orvano.Cli/Commands/Config/` | `PullCommand`, `PlanCommand`, `ApplyCommand`, `ConfigFile` (read, write), `ProjectState` (runs `ConfigReads` over `ApiClient`), `ConfigDiff` (pure: file plus state to changes), `ChangeChecks` (dry runs), `ConfigApplier` (order, requests, agents), `PlanDocument` |
| `cli/Orvano.Cli/Commands/Db/` | `DbPullCommand`; `MigrationFiles` (`description`, pairing); a `MigrationRunner` taken out of `MigrateUpCommand` so `apply` and `db migrate up` share it; `FunctionCommands` gains a reusable deploy and follow |
| `cli/commands.yaml` | No new operation; the hand written paths `pull`, `plan`, `apply`, `db pull` are listed for the tree test |
| `server/src/Modules/Orvano.Modules.Ai/Mcp/McpResourceReader.cs`, `Orvano.Wire/Mcp/McpResources.cs` | AC-27 |
| `tools/fixtures/config/` | `valid/`, `invalid/` (AC-4), `export/` (read answers and the expected document, AC-6) |
| `website/` | `src/content/docs/docs/cli/config-as-code.mdx`, `src/pages/schema/orvano.json.ts` (serves the contract file), `samples/cli/config/orvano.json`, reference page, sidebar |

### File format

```json
{
  "$schema": "https://orvano.dev/schema/orvano.json",
  "version": 1,
  "auth": {
    "sign_in_methods": { "password": true, "magic_link": true, "passcode": false, "sign_up": true },
    "security": {
      "limits": { "sign_in_per_ip": { "max": 20, "window_seconds": 60 } },
      "sign_in_lock": { "max_failures": 10, "window_seconds": 900 },
      "password_min_length": 10,
      "breached_password_check": true
    },
    "oauth_providers": {
      "google": { "enabled": true, "client_id": "123.apps.googleusercontent.com", "client_secret": { "env": "GOOGLE_CLIENT_SECRET" }, "native_client_ids": [] }
    }
  },
  "platforms": [ { "type": "web", "name": "Site", "identifier": "https://app.example.com" } ],
  "storage": {
    "buckets": {
      "avatars": { "max_file_size": 5242880, "allowed_mime_types": ["image/*"], "public": false,
                   "rules": { "read": ["any"], "create": ["users"], "update": ["owner"], "delete": ["owner"] } }
    }
  },
  "database": { "migrations": "orvano/migrations" },
  "realtime": { "rooms": { "chat": { "join": ["users"], "send": ["users"] } } },
  "email": {
    "topics": { "news": { "name": "News", "description": null, "self_service": true } },
    "templates": { "welcome": { "name": "Welcome", "description": null, "subject": "Hi {{ name }}", "text": "Welcome, {{ name }}.", "html": null } }
  },
  "functions": {
    "hello": { "runtime": "node22", "source": "functions/hello", "timeout_ms": 10000, "memory_mb": 256, "concurrency": 10,
               "invoke": ["users"],
               "triggers": [ { "kind": "cron", "cron": "0 * * * *", "time_zone": "UTC", "description": null, "enabled": true } ] }
  },
  "secrets": ["STRIPE_KEY"],
  "webhooks": [ { "url": "https://hooks.example.com/orvano", "events": ["db.notes.*"], "description": null, "enabled": true } ]
}
```

| Part | Shape | Key and grammar | Fields (as the API names them; nullable in *italics*) | Required to create |
|---|---|---|---|---|
| `auth.sign_in_methods` | settings object | none | `password`, `magic_link`, `passcode`, `sign_up` (booleans) | none |
| `auth.security` | settings object | none | `limits` (an object of the seven limit names, each `{max, window_seconds}`; a limit left out is not managed, and an update sends only the limits that differ, which the server merges), `sign_in_lock` `{max_failures, window_seconds}` (compared and sent whole), `password_min_length`, `breached_password_check` | none |
| `auth.oauth_providers` | map | `google`, `apple` | `enabled`, `client_id`, `native_client_ids`; Google `client_secret` (env); Apple `apple_team_id`, `apple_key_id`, `apple_private_key` (env) | every credential (AC-17) |
| `platforms` | list | `type` and `identifier` | `type`, `name`, `identifier` | all three |
| `storage.buckets` | map | `^[a-z0-9][a-z0-9_-]{0,62}$` | `max_file_size`, `allowed_mime_types`, `public`, `rules` `{read, create, update, delete}` | none |
| `database` | object | none | `migrations`: exactly `"orvano/migrations"` (the folder of spec 0031; reserved for a later choice) | `migrations` |
| `realtime.rooms` | map | `*` or spec 0044's prefix grammar; `*` is an ordinary stored rule, and deleting it returns the project to the built in default | `join`, `send` | none |
| `email.topics` | map | `^[a-z0-9][a-z0-9_-]{0,62}$` | `name`, *`description`*, `self_service` | `name` |
| `email.templates` | map | `^[a-z_]{1,40}$` | `name`, *`description`*, `subject`, `text`, *`html`* | `name`, `subject`, `text` |
| `functions` | map | `^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$` | `runtime` (one of `FunctionRuntimes`), `source` (local only, AC-6), `timeout_ms`, `memory_mb`, `concurrency`, `invoke`, `triggers` | `runtime` |
| `functions.<name>.triggers` | list | `kind` with `events` (as a set) or `cron` with `time_zone` (`UTC` when left out, as the server does) | `kind` (`event`, `cron`), `events`, `cron`, `time_zone`, *`description`*, `enabled` | `kind`, and `events` or `cron` |
| `secrets` | list of names | `^[A-Za-z_][A-Za-z0-9_]{0,127}$` | none | |
| `webhooks` | list | `url` (resolved) | `url` (string or env), `events`, *`description`*, `enabled` | `url`, `events` |

Section order (the schema's, the export's and the plan's listing): `auth`, `platforms`, `storage`, `database`, `realtime`, `email`, `functions`, `secrets`, `webhooks`. A map key and a list key are checked locally because they reach URL paths; every other value is checked by the server's dry run (AC-10).

### Reads

| Section | Person (CLI login) | Agent token | Per entry |
|---|---|---|---|
| `auth.sign_in_methods` | `sign_in_methods.get` | same (`auth.read`) | |
| `auth.security` | `security_settings.get` | skipped (no agent mark) | |
| `auth.oauth_providers` | `oauth_provider.list` | skipped | |
| `platforms` | `platform.list` | skipped | |
| `storage.buckets` | `bucket.list` | same (`storage.read`) | |
| `database` | `migration.list?status=applied` | same (`database.read`) | |
| `realtime.rooms` | `room_rule.list` | same (`realtime.read`) | |
| `email.topics` | `email_topic.list` | `topic.list` (`email.read`, as spec 0069) | |
| `email.templates` | `email_template.list` | `template.list` | `email_template.get` / `template.get` |
| `functions` | `function.list` | same (`functions.read`) | `function_trigger.list` |
| `secrets` | `secret.list` | same (`functions.read`) | |
| `webhooks` | `webhook.list` | same (`webhooks.read`) | |

### Diff rules

- An entry in the file and not the project is a create; in the project and not the file, a delete (in a managed collection); in both, an update of exactly the managed fields that differ, sent as one `PATCH` (or `PATCH` of a settings object) holding only those fields.
- Compared as sets (order ignored, as the server normalizes them): rules principal lists, `invoke`, `join`, `send`, `events`, `allowed_mime_types`, `native_client_ids`. Everything else compared exactly.
- A changed key (a webhook URL, a platform identifier, a trigger's schedule or events) is a delete and a create. The server keeps a webhook URL and a cron line as they were sent, so both compare exactly; a new URL gets a new signing secret, and a new trigger starts with no queued firings. Creates run before deletes, so for a moment both webhooks of a changed URL receive events; the docs say so.
- The plan refuses only what it cannot match: when `webhooks` is managed and two project webhooks share one URL (or two platforms one type and identifier), plan and apply exit `7` `cli.config_ambiguous` before any change, naming the IDs, with the hint "Delete one (orvano webhooks delete <id>), or leave this section out of orvano.json."
- A trigger on a function the plan deletes is not a separate change; a trigger on a function the plan creates is created after it.

### Order

Creates and updates first, in this order; then deletes in the reverse order; within a step by key (ordinal):

1. `auth.sign_in_methods`, 2. `auth.security`, 3. `auth.oauth_providers`, 4. `platforms`, 5. `storage.buckets` (a file column names its bucket), 6. migrations, 7. `realtime.rooms`, 8. `email.topics`, 9. `email.templates`, 10. `functions`, 11. their triggers, 12. deploys, 13. `webhooks`.
Deletes: webhooks, triggers, functions, templates, topics, rooms, buckets, platforms, OAuth providers. Table drops happen inside the migrations.

### Who applies

| Change | CLI login | Agent token |
|---|---|---|
| sign in methods update | you | you (`auth.write`) |
| security, OAuth providers, platforms, topics, templates (any change) | you | person (no agent mark) |
| bucket create or update without `rules` or `public` | you | you |
| bucket `rules` or `public` (in a create or update) | you | person (spec 0043, AC-3) |
| bucket delete | you | approval (`bucket.request_delete`) |
| migration files | you | you; the server answers `pending_approval` for a destructive or rules plan (spec 0061) |
| room rule create, update or delete | you | person (a rules change) |
| function create or update without `invoke`; deploy | you | you |
| function `invoke` | you | person (a rules change) |
| function delete | you | approval (`function.request_delete`) |
| trigger create or update | you | you |
| trigger delete, webhook delete | you | person (a delete) |
| webhook create or update | you | you |

The server still checks every call; this table only keeps the agent from trying what it must not do.

### Plan document

```json
{
  "project": { "id": "prj_…", "name": "recipes" },
  "changes": [
    { "id": 1, "section": "storage.buckets", "key": "avatars", "action": "create", "who": "you", "destructive": false,
      "fields": { "max_file_size": { "from": null, "to": 5242880 } }, "confirm": null, "checked": true, "refused": null }
  ],
  "migrations": { "managed": true, "pending": [ { "file": "20261214120000_add_notes.json", "operations": 2, "sha256": "…" } ],
                  "not_in_files": [], "checked": true, "sql": 3, "warnings": [], "confirm": [] },
  "secrets": { "missing": ["STRIPE_KEY"], "unlisted": [] },
  "unmanaged": ["webhooks"],
  "skipped": [ { "section": "auth.security", "code": "agent_token.not_allowed" } ],
  "summary": { "create": 1, "update": 0, "delete": 0, "deploy": 0, "approval": 0, "person": 0 },
  "digest": "sha256:…",
  "dry_run": false
}
```

`action` is `create`, `update`, `delete`, `deploy` or `request_delete`; `refused` is `null` or `{code, detail, hint, errors}`; a secret field's `from` and `to` are `"env:<NAME>"` or `"set"`, never a value.

### Apply result

`{"project", "applied": [<change id>], "migrations": <spec 0031's applied list>, "approvals": [{"change", "approval_id"}], "left": [{"change", "who": "person"}], "webhooks_created": [{"id", "url"}], "secrets": {"missing"}, "dry_run"}`. A webhook URL from the environment shows as `env:<NAME>`.

### API surface

No new operation. The CLI calls, per section, the list and get operations of *Reads*, the create, update and delete operations of each resource (`bucket.*`, `room_rule.*`, `email_topic.*`, `email_template.*`, `function.*`, `function_trigger.*`, `webhook.*`, `platform.*`, `oauth_provider.update|delete`, `sign_in_methods.update`, `security_settings.update`), `bucket.request_delete` and `function.request_delete` for agents, `function_build.create` (with `deploy=true`) and its logs, and `migration.plan|apply|discard`.

| Command | Inputs | Output | Exit codes |
|---|---|---|---|
| `orvano plan [--check] [--out <file>]` | the files, the project | plan document | `0`, `2`, `3`, `4`, `5`, `6` `cli.plan_invalid`, `7` `cli.drift_detected`, `9` |
| `orvano apply [--yes] [--confirm <name>]... [--reason <text>] [--set-secrets] [--deploy] [--plan <file>]` | the same | apply result | as plan, plus `1` `cli.build_failed`, `7` `cli.plan_stale` and `cli.migrations_not_in_files`, `8`, `10` `cli.approval_pending` and `cli.person_required` |
| `orvano pull [--force]` | the project | pull result | `0`, `3`, `4`, `7` `cli.file_exists`, `9` |
| `orvano db pull` | the project, the files | written files | `0`, `2`, `3`, `4`, `9` |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| plan | the project | spec 0031's resolution (`--project`, `ORVANO_PROJECT`, link file) |
| plan | the file's desired state | `orvano.json`, read by `ConfigFile.Read` |
| plan | the project's state | *Reads*, over `ApiClient` with the saved credential |
| plan | an environment value | `CliHost` environment, read at plan time |
| plan | whether a function has code | `function.list`'s `active_deployment` |
| plan | whether a provider has a secret | `oauth_provider.list`'s `has_secret` |
| plan | the pending and remote only migrations | `MigrationFiles.Read` and `Match` over `migration.list?status=applied` |
| plan | `digest` | SHA-256 of the canonical JSON of AC-12's parts |
| apply | each change's ID to act on | the read answers (`webhook.id`, `function_trigger.id`, `platform.id`) |
| apply | the approval ID | `request_delete`'s `pending_approval.id` |
| apply | `--reason` | the flag (at most 500 characters, as `db migrate up`) |
| pull | every value | `ConfigExport.Build` over the read answers |
| pull | env names | fixed: `GOOGLE_CLIENT_SECRET`, `APPLE_PRIVATE_KEY`, `WEBHOOK_URL_<n>` |
| db pull | the file name | the applied migration's `applied_at` (UTC) and description slug |
| db pull | the operations | `migration.get` body's `operations`, every `null` removed |
| MCP resource | `config` | `ConfigExport.Build` over in process reads as the agent |

### Key invariants

- `orvano.json`, a plan document, a `--out` file, every output line and every error hold no secret value, key or token (AC-3, AC-17, AC-18, AC-28).
- Every change goes through the endpoint a person or agent would call by hand; the CLI adds no write path.
- An agent token's apply never sends a delete other than a `request_delete`, and never sends `rules`, `public`, `invoke` or a room rule (AC-19).
- Apply changes nothing before the file reads cleanly, every environment value resolves, the checks pass, drift of AC-16 is clear, and the confirmations are given.
- Applying the same files twice in a row makes no change the second time (convergent, AC-13, AC-26).
- `ConfigExport.Build` is pure: the same answers give the same bytes.

### Security model

Every request carries the caller's own credential; roles (spec 0011), scopes and agent marks (specs 0013, 0033), the agent cap and approvals (spec 0061) apply as for any call. A viewer's plan works (reads only) and its apply is refused by the server at the first change (`403`, exit `4`). Secrets come only from the environment at apply time, and webhook signing secrets created by apply are never shown. Pull writes a URL with user info or a query only as an environment reference, but a token in a URL's path (some chat services put one there) is written as text: the docs say to check webhook URLs before committing, and every URL the commands print is cut (AC-28). A refused check's text passes through `ConfigSecrets` before it prints, in case a server message ever echoes a sent value. Two applies at once are not locked against each other: CI should run one apply per project at a time (the docs say so); the server still checks every change.

### Configuration required

None on the server. The CLI reads the environment variables the file names (`{"env": "NAME"}`).

### Observability

The CLI logs nothing. Each request carries `User-Agent: orvano-cli/<version>` and its own `Idempotency-Key`, so the server's request logs and audit rows show every change apply made, each under the caller.

### Docs site

`/docs/cli/config-as-code/` (AC-29), the reference page's commands and codes, and `/schema/orvano.json`. The page states: the file never holds secrets; changing a webhook URL makes a new webhook with a new secret; code deploys on first apply only; an agent's apply leaves deletes and rules for a person.

### Critical test scenarios

- Happy path: pull from A, apply to empty B, `plan --check` on B is clean and B pulls to the same bytes, verifies AC-6, AC-13, AC-24, AC-25, AC-26.
- Unit: the reader refuses each fixture in `invalid/` with the expected path, the schema agrees, verifies AC-1, AC-3, AC-4.
- Unit: `ConfigDiff` over hand built states: create, update of one field, set compare, key change, unmanaged section, unmanaged field, delete in a managed collection, verifies AC-2, AC-7.
- Unit: `ConfigExport.Build` over `tools/fixtures/config/export/` gives the expected bytes, secrets as env references, verifies AC-6.
- Failure: a refused dry run stops apply before any change (`cli.plan_invalid`), verifies AC-10, AC-13.
- Failure: apply stops halfway (a server error on the third change), a second apply finishes the rest and repeats nothing, verifies AC-13.
- Failure: a project with a console made migration and no file refuses apply with `cli.migrations_not_in_files`; `db pull` fixes it, verifies AC-16, AC-24.
- Confirmation: a bucket delete needs `--yes` and `--confirm bucket:<name>` non interactive (exit `8` otherwise), verifies AC-14.
- Drift: `plan --check` exits `7` after a bucket is changed by hand, `0` after apply, verifies AC-11.
- Stale: `apply --plan` after a change made by hand exits `7` `cli.plan_stale`, verifies AC-21.
- Auth/permission: an agent token with every write scope applies creates and updates, requests approvals for a bucket and a function delete, leaves a webhook delete, a room rule and a bucket's rules for a person, and exits `10`; a viewer's apply exits `4` at the first change, verifies AC-19.
- Secrets: a project with an OAuth provider, a webhook and function secrets; pull, plan, apply and their `--json`, `--out` and errors hold none of the secret values or tokens, verifies AC-3, AC-17, AC-18, AC-28.
- Migrations: two files that create then drop a table apply to a fresh project with no `--confirm`; a pulled `null` description migration pairs by operations, verifies AC-15, AC-23.
- MCP: `orvano://project/config` answers `orvano.config/1` with the same `config` pull writes (webhook URLs cut), verifies AC-27.

## Build plan

Tracer Bullet: the thinnest whole thread first (one section, plan and apply against a real server), then thicken one section at a time.

1. **The thread**: `Orvano.Wire/Config/` with `OrvanoConfig` (version, `storage.buckets` only), `ConfigJsonContext`, `ConfigFile.Read` (strict reader), `ConfigReads` and `ConfigExport` for buckets; CLI `ProjectState`, `ConfigDiff`, `orvano plan` and `orvano apply` for buckets (create, update, delete with `--yes` and `--confirm bucket:<name>`), the plan document, and a CLI integration test against `tools/Orvano.SdkTestServer`, satisfies AC-1, AC-2, AC-7, AC-13, AC-14.
2. **Migrations**: `description` in migration files and the new pairing; the `MigrationRunner` shared with `db migrate up` and the auto confirm; the database section in plan and apply; drift refusal; `orvano db pull`, satisfies AC-8, AC-15, AC-16, AC-23, AC-24.
3. **Every section**: auth (methods, security, providers with env secrets), platforms, rooms, topics, templates, functions with triggers and source deploys, secrets, webhooks (secret never shown); the full order; the checks by dry run, satisfies AC-5, AC-9, AC-10, AC-17, AC-18, AC-20.
4. **Pull and the schema**: `orvano pull`; the export of every section with env references; `contract export` writes `orvano.schema.json`; the reader and schema agreement test over the fixtures; the secret wall, satisfies AC-3, AC-4, AC-6, AC-25.
5. **Plans and agents**: `--check`, `--out`, `apply --plan`, `--dry-run`; agent classification, approval requests, `person` changes and exit `10`, satisfies AC-11, AC-12, AC-19, AC-21, AC-22.
6. **MCP**: `orvano://project/config` on `ConfigExport.Build`; remove `McpProjectConfig`; update spec 0069's tests, satisfies AC-27.
7. **Round trip and close**: the A to B integration test (including a migration made through the endpoints with no file), the secret leak test, docs page, sample, reference, schema route, amendments, satisfies AC-26, AC-28, AC-29.

## Consequences

- The project can live in Git: reviews see every change, and two projects stay equal by applying the same files.
- No contract change beyond the schema file, so the SDKs, MCP tools and pinned operation counts stay as they are.
- Plan makes one request per managed section page and per template and function, plus one dry run per change: a large project's plan takes a few seconds.
- Apply is not one transaction: a failure halfway leaves the project partly changed. Running it again finishes the rest, and the checks make a halfway failure rare, but a person reading the project mid apply can see a half state.
- The migration history only grows; a project with hundreds of console edits gets hundreds of files from `db pull`. Squashing them is a follow-up.
- Changing a webhook's URL in the file makes a new webhook with a new signing secret, which a receiver must learn.
- Function code drift is not detected: apply deploys only a function with no active deployment, or with `--deploy`.
- Sections without an agent mark (security, providers, platforms, email) are person only for agents, so an agent cannot set them up alone; that is the line spec 0033 drew.
- Two applies at once can race; each change is still checked by the server, and the loser fails with a conflict and can run again.

## Follow-up

- [ ] Console export (Settings, "Export orvano.json") after the Vite console (spec 0074): a TypeScript port of `ConfigExport.Build` over `@orvano/management`, pinned to `tools/fixtures/config/export/`; enroll it in the console scope.
- [ ] Sites in `orvano.json` with feature 81 (spec 0076), as a new section with its own reads, keys and order.
- [ ] Auth email templates and project SMTP settings (its password as an env reference) in `orvano.json`.
- [ ] `orvano db squash`: fold applied history into one baseline file for new projects.
- [ ] Function code drift, once a build records a hash the CLI can compute from its own zip.
- [x] `orvano init` (feature 71) writes `orvano.json` with `version`, `$schema` and `database`. Done another way by [spec 0079](../0079-project-init-templates/index.md): `init` writes exactly what `pull` writes, so `plan` is clean.
- [ ] Detect a migration file edited after it was applied (compare a paired file's operations with the applied ones; it needs a rule for fields the server stores that a hand written file left out).
- [ ] A way for CI to learn a webhook's signing secret when apply creates it (today: `orvano webhooks rotate-secret`).
