# 0031. CLI core: a browser device code sign in that mints a revocable CLI login, and the rules every command follows

**Date**: 2026-12-08
**Status**: Accepted

> Amended 2026-12-08 by [spec 0032](../0032-rows-api/index.md): the CLI gains `orvano db rows list|get|count|insert|update|delete <table>`, hand written over the management twins under `/v1/db/tables/{table}/rows`, following this spec's rules for `--json`, `--dry-run` and exit codes.

> Amended 2026-12-08 by [spec 0033](../0033-agent-tokens/index.md): handoff row 38 is done: `ora_` tokens are accepted by `login --token`, `ORVANO_TOKEN` and the saved credential (`^(orl|ora)_[0-9a-hjkmnp-tv-z]{48}$`); `whoami`, `logout`, `link` and `db migrate` work with one, bound to its own project (another one answers `cli.project_mismatch`), and the commands that need a person answer `cli.agent_token_not_allowed`. `orvano agent-tokens create|list|revoke` manages tokens, and the CLI quickstart offers an agent token for CI jobs that only add tables and columns (a drop still needs a person's CLI login).

> Amended 2026-12-09 by [spec 0036](../0036-typed-models-sdk-queries/index.md): the CLI gains `orvano types --lang ts|dart [--out <file>]` (hand written over `schema.types`) and the code `cli.input_invalid` (exit `6`), answered when `--out` names a folder.

> Amended 2026-12-12 by [spec 0061](../0061-approval-queue/index.md): AC-8 adds exit `10` approval pending, `cli.approval_pending`: `db migrate up` with an agent token stops at a file whose apply answers `pending_approval`, keeps its plan and applies nothing after it; the JSON error adds `applied` and `pending`. `db migrate up` gains `--reason <text>` (at most 500 characters, checked locally), sent on every apply.

> Amended 2026-12-13 by [spec 0070](../0070-full-cli-command-set/index.md): feature 67 settles "hand written until feature 67 generates them" the other way: hand written commands keep their small read models, and the generated commands (one per management operation, from `cli/commands.yaml`) pass the server's JSON through, following every rule here. AC-8: `cli.approval_pending` gains `approval` (`id`, `status`, `expires_at`), and exit `8` also covers a delete without `--yes` when nobody can answer. New codes `cli.file_not_found` (exit `5`) and `cli.file_ambiguous` (exit `2`). AC-7: `logs --follow --json` writes JSON Lines, the one exception to one document on stdout. Response files are off, so `@file` is always a value.

> Amended 2026-12-14 by [spec 0075](../0075-config-as-code/index.md): handoff row 66 is done. A migration file may hold `description` beside `operations` (1 to 200 characters, or `null`); files pair with applied migrations by their effective description in order, a `null` one by its operations (spec 0075, AC-23). `orvano apply` confirms without asking a drop of a table an earlier pending file of the same run creates (AC-15). The project folder may also be found by `orvano.json`. The CLI gains `plan`, `apply`, `pull` and `db pull`, and the codes `cli.orvano_json_invalid` (2), `cli.env_missing` (2), `cli.plan_invalid` (6), `cli.drift_detected`, `cli.plan_stale`, `cli.migrations_not_in_files`, `cli.file_exists`, `cli.config_ambiguous` (7) and `cli.person_required` (10). No SQL preview is written beside the files.

> Amended 2026-12-30 by [spec 0104](../0104-first-app-fixes/index.md): AC-17: `db migrate up` always prints its plan, one plain line per operation, on stderr. Not interactive, it applies nothing without `--yes` (`8`, `cli.confirmation_required`, the exact command as the hint), and a drop needs its `--confirm` as well. `--json` gains `changes`, `database`, `closed_tables` and, on that error, `plan`. AC-10: a dry run exits as if `--yes` were given, and says in its text that a real run needs it.

> Amended 2026-12-31: the exchange locks the account row before the request's row, the order every password reset takes them in, so the two cannot deadlock.

## Summary

This spec gives the `orvano` binary its first real commands: `login`, `logout`, `whoami`, `link` and `db migrate new|up|status`. It also fixes the rules every later command follows: `--json` output, `--dry-run`, a non interactive mode, documented exit codes, and the API's `hint` on every error. Signing in works like the GitHub CLI. The CLI shows a short code, you approve it in the console in your browser, and the CLI receives its own token. That token is a "CLI login": tied to your account, carrying your role, ending after 30 idle days or 90 days at most, and revocable at any time. CI uses the same kind of token, printed once by `orvano login --print-token`. Building it means a few new Auth endpoints, one console approval page, the CLI itself, and docs. Because it mints a credential with your full console role, this feature runs at the Beta tier (`/check verify`, then `/test`).

## Requirements

**User stories**:
- As a developer at a terminal, I want `orvano login` to open my browser, let me approve the CLI there, and leave the CLI signed in, so that I never type my password into a terminal.
- As a developer, I want `orvano link` to point this folder at a project, and `orvano db migrate new|up|status` to manage the migration files in `orvano/migrations/`, so that my schema lives in Git and reaches each project the same way.
- As a CI pipeline, I want to run `orvano db migrate up` with a token from a secret, with no browser and no prompt, so that a deploy applies migrations by itself.
- As a coding agent, I want every command to answer in JSON with stable error codes, hints and exit codes, and to try any change as a dry run, so that I can act, check and fix my own mistakes without a human reading text.
- As an instance admin, I want every CLI sign in to need an approval in the console, to show up in the audit log, and to end when I sign out everywhere or change my password, so that a lost laptop or a leaked CI secret can be shut off.
- As a contributor adding commands in features 66, 67, 68, 71 and 73, I want one written set of CLI rules (flags, output, exit codes, files), so that every command behaves the same.

**Acceptance criteria**:

*Server: the CLI sign in*

- **AC-1**: `POST /v1/account/cli_logins` (`cli_login.start`, anonymous) with `{"client_name": "orvano CLI on mbp"}` (1 to 100 characters after trimming, and no character of the Unicode categories `Cc`, `Cf`, `Zl` or `Zp`, so no control or bidi override characters) answers `200` with `device_code` (43 base64url characters, 32 random bytes), `user_code` (8 characters of `BCDFGHJKLMNPQRSTVWXZ` shown as `XXXX-XXXX`), `verification_url` (`<Api:PublicUrl>/console/device/`, with no code in it), `expires_at`, `expires_in` (seconds, `Auth:CliLogins:Lifetime`, default 600) and `interval` (seconds, `Auth:CliLogins:PollInterval`, default 5). It stores one `auth.cli_logins` row holding only the SHA-256 of the device code and `IKeyedHash` of the normalized user code, never either value. It writes no event (a named outbox exception). Over plain HTTP to a host that is not loopback it answers `400` `auth.https_required`. A client address (an IPv4 address, or the `/64` of an IPv6 one) that already holds 10 pending, unexpired requests, or an instance that already holds 1,000, gets `429` `auth.cli_login_throttled` with `Retry-After` (seconds until the oldest counted request expires, at least 1). The response is a secret response, and the endpoint ignores `Idempotency-Key` (`.IgnoresIdempotencyKey()`): a repeated start only leaves one more pending row, which expires. A dry run still enforces the throttle and answers the envelope with codes that were never stored.
- **AC-2**: For a console session caller, `GET /v1/account/cli_logins/{user_code}` (`cli_login.get`; the code in any case, with or without `-` or spaces) answers `200` with `user_code`, `client_name`, `client_ip`, `created_at`, `expires_at`, `status` (`pending`) and `approver_ip` (the caller's own `ClientIp`) for a pending, unexpired request. `POST /v1/account/cli_logins/{user_code}/approve` (`cli_login.approve`) and `.../deny` (`cli_login.deny`) answer `200` with the same body with `status` `approved` or `denied`, and write `cli_login.approved` or `cli_login.denied` with its audit row (actor the approving account, target that account, the browser's IP) in the decision's transaction. Any console session may approve, whatever its role or `access` (an account with no membership gets a CLI login that can read its own session and nothing else). An unknown, expired or already exchanged code answers `404` `auth.cli_login_not_found`; a decided request answers `404` to the read and `409` `auth.cli_login_decided` to a decision. Only an unknown or expired code counts as a miss (in memory, keyed by account ID, lost on restart; a hit does not reset it): the 11th miss of one account within 15 minutes, and every lookup after it in that window, answers `429` `auth.cli_login_throttled` with `Retry-After`. The approve and deny need `Orvano-Csrf` like every console change. A CLI login, a key or a user token caller gets `403` `auth.forbidden` from all three.
- **AC-3**: `POST /v1/account/cli_logins/exchange` (`cli_login.exchange`, anonymous) with `{"device_code": "..."}` answers by the request's state: pending answers `409` `auth.cli_login_pending` with `Retry-After` set to the interval; a poll less than `interval - 1` seconds after the last poll answers `429` `auth.cli_login_slow_down`, raises that request's interval by 5 seconds (at most 60) and sends the new interval as `Retry-After`; denied answers `403` `auth.cli_login_denied` and deletes the row; unknown or expired answers `404` `auth.cli_login_not_found`. The first poll is never early. Approved answers `200` with `token` (`orl_` plus 48 Crockford base32 characters, 240 random bits) and the session body (`session.kind` is `cli`, `csrf_token` is `null`), and, in one transaction under the account's advisory lock, inserts one `auth.account_sessions` row of kind `cli` holding the token's SHA-256, `client_name`, the CLI's IP and `User-Agent`, deletes the flow row, and writes `account.signed_in` (`via: "cli"`, `client_name`) with its audit row (actor the approving account, the CLI's IP). An approved request whose account changed its password after `decided_at` answers `404` and is deleted. A second exchange of the same device code answers `404`; two concurrent exchanges of one approved request give exactly one token. Plain HTTP to a non loopback host answers `400` `auth.https_required`. A dry run evaluates the same states, rolls back every write (the poll time, a raised interval, the delete of a denied row, the session) and answers the envelope with `token: null`. The endpoint ignores `Idempotency-Key` (like refresh) and is a secret response.
- **AC-4**: A request with `Authorization: Bearer orl_...` whose token matches a live CLI login is a CLI login caller: the actor is the account (type `account`), the organization and `CallerRole` come from the membership read on this request, and role checks run exactly as for a console session (a viewer's change answers `403` `auth.role_required`; no membership answers `403` `auth.forbidden` on every role marked endpoint, and a member removed after the token was minted gets that on the next call while the token stays valid). It may call only `management` endpoints (`client` and `server` answer `403` `auth.forbidden`) and needs neither `Orvano-Csrf` nor an `Origin`. It may call every `management` endpoint its role allows, invitations, members, instance settings and API keys included: a CLI login is the console in a terminal, so a CI secret holding one is as powerful as that person's console (the docs say so, and feature 38's agent tokens are the narrow credential). A CLI login ends 30 days after its last use (`Auth:CliSessions:IdleTimeout`) and never lives past 90 days (`Auth:CliSessions:Lifetime`). An unknown, expired or malformed `orl_` token answers `401` `auth.cli_token_invalid` with `WWW-Authenticate: Bearer error="invalid_token"` and a hint to run `orvano login`; refused lookups per address are bounded by the `RejectionLimiter` keyed `"cli_tokens"`. A request that also carries the session cookie is a console session caller (the cookie stage runs first), and an anonymous endpoint ignores the bearer. `last_seen_at` is written at most once every 5 minutes (the existing session touch exception). A `.RequiresSession()` endpoint refuses a CLI login caller with `403` `auth.forbidden` unless it also carries `.AllowsCliLogin()`, which only `account.get_session` (the session body with `session.kind` `cli` and `csrf_token` `null`) and `account.delete_session` (ends only that CLI login, writes `account.signed_out` and its audit row, `204`, no cookie touched; a dry run answers the envelope and ends nothing) carry.
- **AC-5**: An account holds at most 20 CLI logins (`Auth:CliSessions:MaxPerAccount`); the exchange that would make the 21st ends the least recently used CLI login (oldest `last_seen_at`, then oldest `created_at`), counts it in `sessions_ended` and names it in `ended_client_names` on `account.signed_in`. The console session cap (spec 0010) counts console sessions only, and neither cap ever ends a session of the other kind. Sign out everywhere, a password change, a password reset (email or host command) and deleting the account end every CLI login of the account too, and delete its approved requests not yet exchanged (flow rows first, then sessions, in the same transaction). The daily session trim also deletes CLI logins past their idle timeout or lifetime, and `auth.cli_logins` rows that expired more than a day ago (a named outbox exception).
- **AC-6**: The console page `/console/device/` asks a signed out visitor to sign in and comes back (`next=/console/device/`). Signed in, it says "Approving as `<email>` (`<role>`)" with a "Not you? Sign out" link, and asks you to type the code your terminal shows into an empty field; it never takes the code from the URL. After the lookup it shows the request's client name (as plain text), its IP address next to your own, how long ago it started, the line "This gives the CLI your `<role>` access to this instance", and Approve and Deny buttons. After a decision it shows the result from the decision's own answer (it never reads the request again) and says you can close the tab. A not found or expired code, the throttle and a failed decision show as an alert with `role="alert"`. The page passes the axe checks and works with the keyboard alone.

*CLI: the rules every command follows*

- **AC-7**: The native binary `orvano` (Native AOT, published with no trim or AOT warning) has `login`, `logout`, `whoami`, `link` and `db migrate new|up|status`. Every command takes the global options `--json`, `--dry-run`, `--no-input`, `--url <url>` and `--project <id or name>`, and reads `ORVANO_URL`, `ORVANO_TOKEN`, `ORVANO_PROJECT`, `ORVANO_CONFIG_DIR` and `CI`. Without `--json`, the result goes to stdout as plain text, and prompts, progress and errors go to stderr. With `--json`, stdout holds exactly one JSON document (the command's result, `snake_case`) on success and nothing on failure, and stderr holds exactly one JSON error object on failure. No output carries color or terminal escape codes. _Amended 2027-01-01: a log line (`logs`, build logs, a run's lines) may hold anything, so as text each control or invisible character but the tab shows as `\uXXXX`; `--json` carries the line as it is._
- **AC-8**: Exit codes are fixed and documented: `0` done; `1` failed for another reason (an unexpected answer, any `4xx` not named here such as `405`, `408`, `413` or `415`, a server error other than `502`, `503` and `504`, and `db.migration_failed`, a statement that failed at run time); `2` usage (a bad flag or argument, including System.CommandLine's parse errors, which the CLI maps to `cli.usage`; missing input in non interactive mode, not linked, an ambiguous project name, no instance URL, a bad migration file, an unsupported token, plain HTTP, an unclaimed instance); `3` not signed in (no token, any `401`, a sign in denied or expired); `4` forbidden (any `403`, `auth.role_required` included, whose hint names the role); `5` not found (`404`); `6` invalid (`400` and `422`, except a confirmation and `db.migration_failed`); `7` conflict (`409`, `db.apply_in_progress` after its retries included); `8` confirmation required (a destructive migration without matching `--confirm`, or `db.confirmation_required`); `9` unavailable (no connection, a timeout, `429`, `502`, `503`, `504`, after retries); `130` interrupted (Ctrl+C). Every error from the API prints its `code`, `detail`, `hint`, field `errors` and `request_id`; the CLI's own errors use codes under `cli.` with a hint too. The JSON error object is `{"error": {"code", "title", "status", "detail", "hint", "errors", "request_id", "docs_url"}, "exit_code"}`, with `status`, `request_id` and `docs_url` `null` for the CLI's own errors. _Amended 2027-01-01: an error no command names ends in one error object too, never a stack trace: `cli.file_unreadable` (exit `1`) when the file system refuses, and `cli.internal` (exit `1`) for the rest, with the error's type and place but not its message._
- **AC-9**: The CLI is non interactive when `--no-input` is given, when `CI` is set to anything other than empty, `0` or `false`, or when stdin is not a terminal. Then it never prompts and never opens a browser, and a command that needs an answer it does not have exits `2` with `cli.input_required`, whose hint names the flag that supplies it. `--json` alone does not make the CLI non interactive: a prompt still appears, on stderr, and never touches stdout.
- **AC-10**: Every command accepts `--dry-run` and then changes nothing, locally or on the server: `login` checks the instance with `GET /v1/setup` (and a given `--token`) and saves nothing and starts no sign in; `logout` sends its delete as an `Orvano-Dry-Run` call and keeps the credential (`logout --local --dry-run` reports what it would remove); `link` checks the project and writes nothing; `db migrate new` prints the path it would write; `db migrate up` runs only its check (AC-17). `whoami` and `db migrate status` change nothing anyway and behave the same. Every JSON result of a dry run carries `"dry_run": true`, and the exit code is the one the real run would give at the point the dry run stops.

*CLI: the commands*

- **AC-11**: `orvano login [--url <url>] [--name <client name>] [--no-browser] [--print-token]` first reads `GET /v1/setup`: an unclaimed instance exits `2` with `cli.instance_unclaimed` (hint: open `<url>/console/setup/`), and an answer that is not Orvano's exits `1` `cli.unexpected`. It then starts a CLI sign in with the client name `orvano CLI on <host name>` (or `--name`), prints the code and `verification_url` to stderr (with `--json`, one JSON line holding them), and when interactive and not `--no-browser` opens the browser, but only when `verification_url`'s origin equals the instance URL; otherwise it prints a warning that the server's public URL differs and opens nothing. It polls (the first poll after one interval, then at the server's interval plus up to 1 second of jitter, honoring `slow_down` and `Retry-After`) until approved, denied (`3`, `cli.login_denied`), not found or past its own deadline of `expires_in` (`3`, `cli.login_expired`). On approval it saves the token under the instance URL in `credentials.json` and makes that URL the default, then prints the account, organization and role, and a stderr notice naming any CLI logins the cap ended. With `--print-token` it prints the token instead (stdout, or `token` in the JSON) and saves nothing. With `CI` set and no `--token`, it exits `2` (`cli.input_required`) before calling the server. A URL that is not `https`, other than on `localhost`, `*.localhost`, `127.0.0.1` or `::1`, or that holds a path other than `/`, exits `2` (`cli.url_invalid` or `cli.https_required`). Ctrl+C sends nothing (the request expires).
- **AC-12**: `orvano login --token <value>` (or `--token -`, reading one line from stdin) checks the token with `GET /v1/account/session` and saves it like AC-11. A token that does not match `^orl_[0-9a-hjkmnp-tv-z]{48}$` (lowercase only, as minted, like every Orvano token), such as `ork_` (an API key) or `ora_` (an agent token, before feature 38), exits `2` with `cli.token_unsupported` and a hint that explains why and points at `orvano login --print-token`, before any call. The same check runs on `ORVANO_TOKEN` and on a saved token before any call. `ORVANO_TOKEN` is used by every command without being saved, and wins over a saved token. A token is sent only to an instance URL that came from `--url`, `ORVANO_URL` or `default_url`, or to the link file's URL when a credential is saved for that exact URL: with `ORVANO_TOKEN` set and the URL known only from the link file, the command exits `2` with `cli.no_instance` (hint: set `ORVANO_URL`), so a cloned repository cannot send a CI secret to a host of its choosing.
- **AC-13**: `orvano logout [--local]` revokes the CLI login with `DELETE /v1/account/session`, then removes the saved credential for that URL, and prints `revoked: true`. A `401` still removes it, with `revoked: false`. No connection or a `5xx` keeps the file and exits `9` with a hint to retry or use `--local`, which removes the file without calling the server. With `ORVANO_TOKEN` set, logout revokes that token and leaves the file alone (`removed: false`, exit `0` even on a `401`). With nothing saved and no `ORVANO_TOKEN`, it exits `0` with `revoked: false, removed: false`. `orvano whoami` reads `GET /v1/account/session` and prints the URL, where the credential came from (`stored` or `env`), the account, organization, role, access, the session times and the linked project as the link file stores it (or none); not signed in exits `3` with `cli.not_signed_in`. Every command prints a stderr notice when the credential's `expires_at` (saved at login, refreshed by `whoami`) is less than 7 days away.
- **AC-14**: `orvano link [--project <prj_id or name>]` lists the organization's projects (every page of `project.list`), lets you pick one when interactive, needs `--project` otherwise (`2`, `cli.input_required`), and writes `.orvano/link.json` (`url`, `project_id`, `project_name`) and `.orvano/.gitignore` (`*`) at the project root. A command that acts in a project takes it from `--project`, then `ORVANO_PROJECT`, then the link file when its `url` equals the instance URL in use, sends it as `Orvano-Project`, and without one exits `2` with `cli.not_linked`. A `prj_` value is sent as is; any other value is a name, resolved by exact, case sensitive match over every page of `project.list`. No match (or a `404` `project.not_found` for an ID) exits `5` with `cli.project_not_found`; several matches exit `2` with `cli.project_ambiguous`.
- **AC-15**: `orvano db migrate new <name>` (`^[a-z0-9][a-z0-9_]{0,62}$`) writes `orvano/migrations/<UTC yyyyMMddHHmmss>_<name>.json` holding `{"operations": []}` under the project root and prints its path. It calls no server. A file with that name already present exits `2` with `cli.migration_exists`.
- **AC-16**: `orvano db migrate status` (viewer is enough) reads the local migration files and every applied migration of the project (`migration.list` with `status=applied`, every page; planned and expired ones are ignored) and matches them by the migration's `description` equal to the file's name without `.json`. When several applied migrations share a file's name, the earliest applied one matches and the rest are `remote_only`; one with no `description` is `remote_only`. It prints each file as `applied` (with the migration ID, version and time) or `pending`, flags a pending file that sorts before the newest applied one as `out_of_order`, and lists applied migrations that match no file as `remote_only`. It exits `0`, and its JSON carries `pending` (a count) and `schema_version`. A `.json` file in `orvano/migrations/` whose name breaks `^[0-9]{14}_[a-z0-9][a-z0-9_]{0,62}\.json$`, or whose body is not an object holding exactly an `operations` array of at most 500 objects, exits `2` with `cli.migration_file_invalid` naming the file; other files are ignored.
- **AC-17**: `orvano db migrate up [--confirm <name>]... [--yes]` refuses a pending file with no operations (`2`, `cli.migration_file_invalid`, "add operations or delete the file") before any call, then checks every pending file: one `Orvano-Dry-Run` plan of all their operations in order (sent with no `Idempotency-Key`), and a local count of the names each file's own plan will put in `confirm` (by spec 0028's rule, applied per file: every `drop_table` and `drop_column` except a drop of a table or column created earlier in the same file, and a column of a table that file drops). Field errors are reported against the file and operation they came from, and exit `6` with nothing applied. The names needed are the check's `confirm` plus the local count; each must be given by `--confirm` (repeatable) or typed at the prompt when interactive; otherwise it exits `8` with `cli.confirmation_required`, the names, and the exact command to run, with nothing applied. When interactive it shows the SQL count, warnings and files, and asks before applying unless `--yes`. Then, per pending file in name order, it plans (`description` the file's name) and applies with that plan's `confirm`. A pending file flagged `out_of_order` is applied too, with a stderr warning and `out_of_order: true` on its entry. It stops at the first failure, discards that file's plan, and exits by the error; files applied before it stay applied, and a rerun skips them because their names now match applied migrations. It prints each applied file with its migration ID, version and warnings. With nothing pending it says so and exits `0`. When the pending files hold more than 500 operations together, the combined check is skipped (the local count still runs) and each file is checked when it is planned. `--dry-run` runs the check only and prints its SQL, warnings and `confirm`.
- **AC-18**: Every request carries `User-Agent: orvano-cli/<version> (<os>; <arch>)`. Every `POST`, `PATCH` and `DELETE` sends a fresh `Idempotency-Key` that its retries reuse, except the start, the exchange and the precheck plan, which send none. A `GET`, or a change with its key, is retried up to 2 more times on no connection, `502`, `503`, `504`, and `429` or `409` `db.apply_in_progress` whose `Retry-After` is at most 30 seconds, waiting `Retry-After` or 1 then 2 seconds. The start is retried like a `GET`. The exchange is never retried after the request was sent: a timeout or `5xx` there exits `9` with `cli.network` and the hint "run orvano login again", since the token may already exist; a connection refused before sending is retried by the poll loop until its deadline. A request times out after 30 seconds, an apply after 660 (above the largest `Database:Migrations:ApplyTimeout`, 10 minutes).

*Close*

- **AC-19**: `contract/` gains the five operations, a `cliLogin` bearer security scheme listed on every `management` operation a CLI login may call, the two events, the changed `account.signed_in` payload and session body, and the new error codes; `contract export --check` and `generate --check` pass and each operation has a contract case; the private `@orvano/management` package gains the `cli_login` service and the public SDKs gain nothing. `cli/Orvano.Cli.Tests` holds the CLI's unit tests and a CLI integration suite that runs against `tools/Orvano.SdkTestServer` (which now mints a CLI token through the device flow and writes it as `cli_token`), covering `login --token`, `whoami`, `link`, `db migrate new`, `up` (with `--confirm`), `status` and `logout`. The docs site gains a "CLI" sidebar group with `/docs/cli/quickstart/` and `/docs/cli/reference/` (every rule above, the exit codes, the `cli.` codes, the files and the environment variables), and a sample migration file that the CLI's tests parse. The release pipeline still builds all six binaries.

## Decision

**Chosen option**: Option 1: a device code sign in owned by the Auth module that mints an opaque, account bound CLI login stored beside console sessions, and a hand written CLI that follows one documented set of rules.

The CLI holds an `orl_` token tied to the person who approved it, in an owner only `credentials.json`; CI uses the same kind of token, printed once, and agent tokens (feature 38) slot in later by prefix.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Your answers, fixed as requirements:
- **CI credential**: the CLI login token; `orvano login --print-token` prints one for a CI secret. API keys are refused by `login --token` with a hint; agent tokens join by prefix in feature 38.
- **Lifetime**: 30 days idle, 90 days at most, both settings.
- **Storage**: an owner only `credentials.json` in the user config folder.
- **Link**: `.orvano/link.json`, gitignored by its own `.gitignore`.
- **Migration tracking**: the file's name is the migration's `description`; no Database module change.
- **Tier**: Beta. The scope puts sign in, sessions and tokens at Beta, and a CLI login carries the full console role, so `/test` runs after `/check verify`.

Calls made here (the reasoning and runner up for each are in `rationale.md`):
- **Orvano shaped endpoints, RFC 8628 semantics**: the device code flow's states and timing (`pending`, `slow_down`, denied, expired, a polling interval), answered as Orvano problems under `/v1/account/cli_logins`, not an OAuth token endpoint. Runner up: the OAuth form encoded `/oauth/token` grant, which belongs to the OAuth server of features 38 and 39.
- **CLI logins live in `auth.account_sessions`** with a `kind` column, so sign out everywhere, a password change or reset, account deletion and the trim end them with no new code. Runner up: a separate `auth.cli_sessions` table.
- **Token `orl_` plus 48 Crockford base32 characters**, stored as SHA-256 (the API key and reset token pattern). `orl` joins the reserved secret prefixes. Runner up: reuse the 43 character cookie format, which a secret scanner cannot tell apart.
- **The user code is stored as `IKeyedHash`** (purpose `auth.cli_login.user_code`), the project rule for short compared secrets; the device code as SHA-256 (high entropy). Runner up: store the user code plainly to show it, which a dump would reveal.
- **Approval writes an event** (`cli_login.approved`, `cli_login.denied`) and the exchange writes `account.signed_in` with `via: "cli"`: the approval is the human act an admin looks for in the audit log, the exchange is the moment the credential exists. Start, polls, the delete at exchange and the trim are a named exception (the precedent of `auth.oauth_flows`).
- **Caps per kind**: 20 CLI logins and 50 console sessions per account, counted apart, so many CLI sign ins never sign you out of the console. The CLI cap ends the least recently used login, not the oldest, so a CI token in daily use survives a burst of laptop sign ins.
- **A CLI login has the account's full role**, every `management` endpoint included: it is the console in a terminal, like the GitHub CLI's token. Runner up: a deny mark on members, invitations and instance settings, which would split the console's power by credential before feature 38 defines scopes for agents, and touches other modules' endpoints while feature 29 builds beside this one.
- **You type the code in the console**; the page never takes it from a link (GitHub's model). A prefilled link lets a phisher's link carry the phisher's code, which makes "compare the code" meaningless.
- **Throttles**: 10 pending requests per client address (IPv4, or an IPv6 `/64`) and 1,000 per instance at start, counted under an advisory lock per address; 10 not found lookups per account per 15 minutes in the console (in memory); RFC style `slow_down` on polling. Runner up: the per project `AuthLimiter`, which is for end users.
- **Exit codes as classes**, not one per error: the JSON `code` carries the detail, the exit code the action (fix input, sign in, confirm, retry). Runner up: `sysexits.h` numbers, which few tools and agents read.
- **Errors as one JSON object on stderr** with `--json`, so `orvano ... --json | jq` never sees an error document. Runner up: a `{ok, data, error}` envelope on stdout, which every success then pays for.
- **`db migrate up` checks everything first** with one dry run plan of all pending operations plus a local count of each file's drops, so a bad file or a missing `--confirm` usually stops it before anything applies. The check is advisory past the first file: a failure only a real plan or apply finds (a stale plan, an apply in progress, a statement that fails, more than 500 operations together) stops the run with earlier files applied, and a rerun picks up where it stopped. Runner up: plan file by file with no check, which leaves the first files applied when a later one is wrong far more often.
- **Discard a plan the CLI cannot apply** (a failed apply, a refused confirmation), so failed runs do not fill the 100 open plan limit.
- **Hand written HTTP over `Orvano.Wire`**: the CLI may reference Wire only, and the generated command tree is feature 67's. Its own response types sit in a CLI JSON source generator context.
- **`Orvano.Cli.Tests` references the `Orvano.Cli` executable**, a second named exception to the rule that tests reference libraries only, as spec 0001 already planned. End to end coverage runs against the SDK test server, which already starts a real Orvano.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, CLI | `orvano login` stores a CLI login (`orl_`, 30 days idle, 90 days at most) approved at `/console/device/`; `--token` and `ORVANO_TOKEN` take that token, printed for CI by `login --print-token`; `orvano link` writes `.orvano/link.json`; the exit codes and `cli.` error codes are on `/docs/cli/reference/` (spec 0031) |
| `docs/design/spec.md`, Core platform model | A CLI login row: `orl_…`, the approving account, its role, 30 days idle and 90 days at most, revocable, ended by sign out everywhere (spec 0031) |
| Spec 0005, reserved secret prefixes | Adds `orl` (CLI login token). Also records `ore` (spec 0018) and `orc` (spec 0024) if missing |
| Spec 0006, surface table | "A CLI login" is a caller with `Authorization: Bearer orl_…` (spec 0031) |
| Spec 0010 | `auth.account_sessions` gains `kind` and `client_name`; the session cap counts per kind; AC-12's "CLI logins later" is done: a CLI login may call `account.get_session` and `account.delete_session` only; the session body gains `session.kind`; `account.signed_in` gains `via` and `client_name`. Handoff row 36 done |
| Spec 0011, handoff row 36 | Done: the CLI login `Identify` branch sets `CallerRole` from the membership |
| Spec 0012, handoff row 36 | `orvano projects` and `orvano platforms` move to feature 67 |
| Spec 0013, handoff row 36 | A CLI in CI uses a CLI login token, never a key; `orvano keys` moves to feature 67 |
| Spec 0028, handoff row 36 | Feature 36 builds `db migrate new|up|status` over `orvano/migrations/*.json`, matching a file to an applied migration by `description`; `orvano plan` and `orvano apply` (the diff of `orvano.json`) stay with feature 66 |
| Spec 0001 | `cli/Orvano.Cli.Tests` exists and may reference the `Orvano.Cli` executable (a case in `ReferenceRules.cs`) |
| Root `AGENTS.md` | Outbox exceptions gain the `auth.cli_logins` rows (written by start and polls, deleted by the exchange, a denial's exchange, ending an account's sessions or the trim); `.IgnoresIdempotencyKey()` gains the start and the exchange. For `/sync` |
| `cli/AGENTS.md` | The command rules, layout and tests. For `/sync` |
| `docs/scope/cli.md` | Row 36 tagged `· Beta`; rows 66, 67, 71 and 73 note the rules they inherit |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Auth/CliLogins/` | `CliLoginEndpoints` (the five endpoints), `CliLoginStore` (over `auth.cli_logins`), `CliLoginCodes` (device code, user code, normalize, `IKeyedHash`), `CliTokens` (`orl_` tokens, the lookup by hash and kind), `CliTokenIdentifyStage` (`Identify` order 110), `CliCaller` (the feature `Authorize` reads), `CliLoginThrottle` (the per account miss counter) |
| `.../Sessions/` | `AuthStages.cs`: `Authorize` handles a `CliCaller` (management only, no CSRF or `Origin`, `/v1/account` refused except the two marked `.AllowsCliLogin()`); `SessionTokens` looks up `kind = 'console'` only; `SessionEndpoints` gains the CLI branch of read and sign out; `SessionIssuer` and the cap count per kind; `SessionBodies` gains `session.kind`; `TrimSessionsJob` also trims `auth.cli_logins` |
| `server/src/Orvano.Infrastructure/Api/Contract/ContractPostPass.cs` | The `cliLogin` security scheme (`http` bearer, `orl_…`) beside `session` on the management operations a CLI login may call |
| `.../Persistence/` | `auth.account_sessions.kind` and `client_name`, `auth.cli_logins`, in a regenerated `InitialAuth` |
| `.../AuthOptions.cs`, `AuthErrors.cs`, `AuthMetrics.cs`, `AuthModule.cs` | `CliSessions` and `CliLogins` settings, the error codes, the counter, the wiring |
| `server/src/Orvano.Wire/Events/AccountEvents.cs` (or a new `CliLoginEvents.cs`) | `cli_login.approved`, `cli_login.denied`; `via` and `client_name` on `account.signed_in` |
| `console/src/app/(entry)/device/`, `console/src/auth/` | The approval page; the session gate lets a signed in person stay on it |
| `console/tests/device.spec.ts` | The page's Playwright and axe tests |
| `cli/Orvano.Cli/` | `Program.cs` (the root command and global options), `Core/` (`CliContext`, `Output`, `ExitCodes`, `CliErrors`, `Interactivity`, `ApiClient`, `CliJsonContext`, `ConfigStore`, `ProjectRoot`), `Commands/Auth/` (`login`, `logout`, `whoami`), `Commands/Link/`, `Commands/Db/` (`MigrationFiles`, `new`, `up`, `status`) |
| `cli/Orvano.Cli.Tests/` | xUnit v3: unit tests over a fake `HttpMessageHandler` and a temp folder, and the `Integration` class against the SDK test server |
| `tools/Orvano.SdkTestServer/` | Mints a CLI token through the device flow with its admin session; writes `cli_token` |
| `server/tests/Orvano.IntegrationTests/CliLogin*Tests.cs`, `Support/CliTestSupport.cs`, `ContractCases` | The server tests; helpers to start, approve and exchange |
| `server/tests/Orvano.ArchitectureTests/ReferenceRules.cs` | The `Orvano.Cli.Tests` case |
| `.github/workflows/ci.yml`, `.github/scripts/ci-changes.sh` | The SDK integration job also runs the CLI integration suite; `cli/*` turns that job on; the .NET job publishes the CLI for `linux-x64` with warnings as errors if no job does yet |
| `website/src/content/docs/docs/cli/quickstart.mdx`, `reference.mdx`, `website/samples/cli/20261208120000_add_posts.json`, `website/astro.config.mjs`, `website/tests/docs.spec.ts` | The docs pages, the sample migration file, the sidebar group, the sidebar test |
| `contract/`, `sdks/` | Regenerated |

### Data model

Schema `auth` (EF Core, the one `InitialAuth` baseline regenerated; dev databases recreated).

**`auth.account_sessions`** gains:

| Column | Type | Notes |
|---|---|---|
| `kind` | `text` not null, default `'console'` | Check `kind IN ('console', 'cli')` |
| `client_name` | `text` null | The CLI's client name, 1 to 100 characters; `null` for console sessions |

The index on `(account_id, created_at)` becomes `(account_id, kind, created_at)` for the per kind cap. `token_hash` stays unique across both kinds. `expires_at` is `created_at` plus the kind's lifetime; idle is `last_seen_at` plus the kind's idle timeout.

**`auth.cli_logins`** (new; no `project_id`, so no wall):

| Column | Type | Notes |
|---|---|---|
| `id` | `uuid` | Primary key, `Guid.CreateVersion7()`; never on the wire |
| `device_code_hash` | `bytea` not null | SHA-256 of the 32 raw bytes; unique |
| `user_code_hash` | `bytea` not null | `IKeyedHash.Compute("auth.cli_login.user_code", normalized code)`; unique |
| `status` | `text` not null | `pending`, `approved` or `denied` (check) |
| `account_id` | `uuid` null | Set by the decision; foreign key to `auth.accounts`, delete cascades |
| `client_name` | `text` not null | 1 to 100 characters |
| `client_ip` | `inet` null | The start request's `ClientIp` |
| `user_agent` | `text` null | Cut to 512 characters |
| `interval_seconds` | `integer` not null | Starts at `PollInterval`, plus 5 per `slow_down`, at most 60 |
| `created_at`, `expires_at` | `timestamptz` not null | `expires_at` = `created_at` + `Auth:CliLogins:Lifetime` |
| `last_polled_at`, `decided_at` | `timestamptz` null | |

Checks: `account_id` and `decided_at` are set exactly when `status <> 'pending'`. Index on `(client_ip) WHERE status = 'pending'` for the start throttle (an IPv6 address is counted by its `/64` with `client_ip << $network`), on `(account_id) WHERE account_id IS NOT NULL` for the deletes when an account's sessions end, and on `expires_at` for the trim.

**Relationships**: `auth.cli_logins.account_id` → `auth.accounts.id` (many to one, cascade); `auth.account_sessions.account_id` unchanged.

### Tokens and formats

- **Device code**: 32 bytes from `RandomNumberGenerator`, base64url without padding (43 characters). Stored as SHA-256 of the raw bytes. Compared by hash lookup.
- **User code**: 8 characters drawn uniformly from `BCDFGHJKLMNPQRSTVWXZ` (20 letters, no vowels, so no words; about 34.6 bits; with the longest `Auth:CliLogins:Lifetime` of 30 minutes and 10 misses per account per 15 minutes an account gets about 20 guesses at one code, a chance near 1 in 1.2 billion), shown as `XXXX-XXXX`. Typed input is normalized by removing spaces and `-` and uppercasing; anything else (another length or letter) is not found. A collision on insert makes a new code (up to 3 tries, then `503` `service.unavailable`).
- **CLI token**: `orl_` plus 48 characters of Crockford base32 (30 random bytes, lowercase `0-9a-hjkmnp-tv-z`, the refresh token's shape), like `ApiKeySecret`. Stored as SHA-256 of the full token text in `auth.account_sessions.token_hash`. Recognized in `Identify` by the `orl_` prefix; the CLI's own copy of the shape check lives in `Core/CliToken.cs`.

### Request pipeline

**Identify** (order 110, `CliTokenIdentifyStage`, after the cookie stage at 100 and before the user token stage at 120 and the key stage at 150):
1. No `/v1` endpoint, a caller already set, an anonymous endpoint, or no `Authorization: Bearer orl_` header: pass.
2. Not `orl_` plus 48 Crockford characters, or the `"cli_tokens"` limiter refuses the address: leave a `RejectedCredential` (`auth.cli_token_invalid`), count it, pass.
3. Look up `token_hash` with `kind = 'cli'`, joined to the account; past `expires_at` or past `last_seen_at` plus `CliSessions:IdleTimeout` is rejected (step 2's refusal).
4. Valid: read the membership through `IMembershipDirectory`, `TenantContextHolder.Set(Actor(Account, id, name), organization)`, set `CallerRole`, set `CliCaller` (session ID, account ID). Touch `last_seen_at` when older than 5 minutes.

The user token stage (120) and the key stage (150) skip a request whose caller is already set and never read an `orl_` token; a bearer that is neither (not a JWT, not `ork_`) keeps their current refusal.

**Authorize** changes (Auth, stage 8):
- The CSRF and `Origin` steps apply to a `SessionCaller` only; a `CliCaller` skips them (it sends no cookie).
- A `CliCaller` on an endpoint whose surface is not `management`: `403` `auth.forbidden` ("A CLI login may call only management endpoints.").
- `.RequiresSession()` with a `CliCaller`: `403` `auth.forbidden` unless the endpoint also carries `.AllowsCliLogin()` (only `account.get_session` and `account.delete_session`).
- Role steps: unchanged; `CallerRole` comes from the CLI stage.

### Flows

**Start** (`cli_login.start`, `.AllowAnonymous()`, `.IgnoresSession()`, `.WithSecretResponse()`):
1. HTTPS guard (the claim's, spec 0010). Validate `client_name` (length, and no `Cc`, `Cf`, `Zl` or `Zp` character).
2. In one transaction: take `pg_advisory_xact_lock` on `orvano.cli_login:<address or /64>`; count pending, unexpired rows for that address and for the instance; at 10 or 1,000, answer `429` `auth.cli_login_throttled` with `Retry-After`. Insert the row (`pending`, `interval_seconds` from settings). Commit directly (no event; a named exception), and in a dry run roll back and answer the envelope with the would be codes. `ClientIp` is the forwarded address only behind `Api:TrustedProxies` (spec 0006); a self hoster whose proxy is not trusted shares one address, and the docs say to set it.
3. Answer `200` with the codes and URLs (`PublicUrl` builds the URL, never the request's host).

**Read, approve, deny** (console session, `.RequiresSession()`; approve and deny need `Orvano-Csrf`):
1. Normalize the code. When the account's misses in the last 15 minutes have reached 10, answer `429` `auth.cli_login_throttled` with `Retry-After`.
2. Look up by `user_code_hash` with `FOR UPDATE` (approve and deny). Missing or expired: count a miss, `404` `auth.cli_login_not_found`. A decided row: `404` to the read and `409` `auth.cli_login_decided` to a decision, neither counted as a miss.
3. Approve or deny: set `status`, `account_id`, `decided_at`; write `cli_login.approved` or `cli_login.denied` and its audit row; commit through `ChangeCommitter` (or the EF commit point). The answer carries everything the page shows afterwards.

**Exchange** (`cli_login.exchange`, `.AllowAnonymous()`, `.SignsIn()`, `.IgnoresIdempotencyKey()`, `.WithSecretResponse()`):
1. HTTPS guard. Validate `device_code` (43 base64url characters, else `404`).
2. In one transaction, read the row by `device_code_hash`, lock the account that decided it, if one did (`AccountResetStore.LockAccountAsync`, which also serializes two exchanges for one account against the cap), then lock the row by `device_code_hash`. Missing or expired: `404`. `last_polled_at` less than `interval_seconds - 1` seconds before now: raise the interval (plus 5, at most 60), set `last_polled_at`, commit, `429` `auth.cli_login_slow_down`. Otherwise set `last_polled_at`.
3. `pending`, or decided after the first read: commit, `409` `auth.cli_login_pending` with `Retry-After: interval_seconds`. `denied`: delete the row, commit, `403` `auth.cli_login_denied`.
4. `approved`: an account whose `password_changed_at` is after `decided_at`: delete the row, commit, `404`. Otherwise set the caller to the account (`TenantContextHolder.Set`), end the least recently used CLI logins past `MaxPerAccount - 1`, insert the CLI session, delete the flow row, write `account.signed_in` (`via: cli`, `client_name`, `session_id`, `sessions_ended`, `ended_client_names`) and its audit row, commit. Answer `200` with `token`, the session body and `sessions_ended`. In a dry run every write of steps 2 to 4 rolls back and `token` is `null`.

**Read and sign out with a CLI login** (`account.get_session`, `account.delete_session`): the CLI branch reads the CLI session (kind `cli`, `csrf_token: null`); sign out deletes that row only and writes `account.signed_out` (`all: false`, `sessions_ended: 1`) with its audit row.

**Sign out everywhere, password change, password reset**: first delete the account's rows in `auth.cli_logins`, then (as today) every row of the account in `auth.account_sessions`, which now includes CLI logins. The order matters: an exchange that holds a flow row then finds it gone, and one that committed first loses its session. The password change keeps inserting a new console session for its caller only.

**Trim** (the existing daily `TrimSessionsJob`): delete CLI logins with `expires_at < now` or `last_seen_at + CliSessions:IdleTimeout < now` (each kind with its own timeouts), and `auth.cli_logins` rows with `expires_at < now - 1 day`, in batches.

### State transitions

CLI sign in request: `pending` → `approved` (approve) → deleted (exchange gives the token). `pending` → `denied` (deny) → deleted (the next exchange reports it). Any state past `expires_at` reads as not found and is trimmed a day later. A decision is final.

CLI login (session of kind `cli`): `active` → ended (logout, sign out everywhere, a password change or reset, account deletion, the cap) or expired (idle or lifetime). Ended rows are deleted; expired rows are trimmed.

### API surface

All under `/v1/account`, tagged `management` (the private `@orvano/management` package, for the console and the CLI).

| Name | Method and path | Access | Body | Success | Errors |
|---|---|---|---|---|---|
| `cli_login.start` | `POST /cli_logins` | anonymous, `.IgnoresSession()`, ignores `Idempotency-Key` | `client_name: string` (req) | `200` `CliLoginStart` | `400` `request.validation_failed`, `auth.https_required`; `429` `auth.cli_login_throttled` |
| `cli_login.get` | `GET /cli_logins/{user_code}` | `.RequiresSession()` | | `200` `CliLoginRequest` | `404` `auth.cli_login_not_found`, `429` `auth.cli_login_throttled` |
| `cli_login.approve` | `POST /cli_logins/{user_code}/approve` | `.RequiresSession()`, CSRF | none | `200` `CliLoginRequest` (`status: approved`) | `404`, `409` `auth.cli_login_decided`, `429`, `403` `auth.csrf_failed` |
| `cli_login.deny` | `POST /cli_logins/{user_code}/deny` | `.RequiresSession()`, CSRF | none | `200` `CliLoginRequest` (`status: denied`) | same |
| `cli_login.exchange` | `POST /cli_logins/exchange` | anonymous, `.SignsIn()`, ignores `Idempotency-Key` | `device_code: string` (req) | `200` `CliLoginToken` | `409` `auth.cli_login_pending`, `429` `auth.cli_login_slow_down`, `403` `auth.cli_login_denied`, `404` `auth.cli_login_not_found`, `400` `auth.https_required` |
| `account.get_session` | `GET /session` | console session or CLI login | | `200` session body | `401` |
| `account.delete_session` | `DELETE /session` | console session or CLI login | | `204` (a dry run: `200` envelope) | `401`, `403` `auth.csrf_failed` (console) |

Bodies:
- `CliLoginStart`: `device_code`, `user_code`, `verification_url`, `expires_at`, `expires_in`, `interval`.
- `CliLoginRequest`: `user_code` (formatted `XXXX-XXXX`), `client_name`, `client_ip` (string or `null`), `approver_ip` (the caller's `ClientIp`, string or `null`), `created_at`, `expires_at`, `status` (`pending`, `approved`, `denied`).
- `CliLoginToken`: `token` (string, `null` in a dry run), `sessions_ended` (CLI logins the cap ended), `ended_client_names`, plus the session body fields (`session`, `account`, `organization`, `role`, `access`, `csrf_token: null`).
- Session body: `session` gains `kind` (`console` or `cli`); everything else as spec 0010 and 0011.

The route `exchange` is a literal segment and wins over `{user_code}`, which is never 8 letters spelling `EXCHANGE` (no vowels in the alphabet).

### Events

| Type | Payload | Audit |
|---|---|---|
| `cli_login.approved` | `account_id`, `client_name` | actor the account, target `account` and its ID, `diff` `AuditDiff.Of(null, {client_name, status: approved})` |
| `cli_login.denied` | `account_id`, `client_name` | same with `status: denied` |
| `account.signed_in` (changed) | adds `via` (`console` or `cli`), `client_name` (`null` for console) and `ended_client_names` (the CLI logins the cap ended; empty for console) | unchanged shape; the exchange's row has the CLI's IP |

### Error codes

| Code | Status | Meaning and hint |
|---|---|---|
| `auth.cli_login_not_found` | 404 | No such CLI sign in request, or it expired. Hint: run `orvano login` again |
| `auth.cli_login_decided` | 409 | It was already approved or denied |
| `auth.cli_login_pending` | 409 | Not approved yet; poll again after `Retry-After` |
| `auth.cli_login_slow_down` | 429 | Polled too soon; the interval grew; wait `Retry-After` |
| `auth.cli_login_denied` | 403 | The request was denied in the console |
| `auth.cli_login_throttled` | 429 | Too many requests from this address, or too many wrong codes; wait `Retry-After` |
| `auth.cli_token_invalid` | 401 | The CLI token is unknown, expired or revoked. Hint: run `orvano login` |

Each with a description and `docs_url` `/docs/cli/reference/`.

### The CLI

**Layout** (`cli/Orvano.Cli/`, folder by feature): `Program.cs` builds the System.CommandLine tree and maps every exception to an exit code in one place; `Core/` holds the shared parts; `Commands/<Area>/` holds one class per command with its options, handler and output types.

**Global options** (recursive on the root): `--json`, `--dry-run`, `--no-input`, `--url <url>`, `--project <id or name>`. `--version` and `--help` come from System.CommandLine. Command options: `login --token <value|->`, `--name`, `--no-browser`, `--print-token`; `logout --local`; `link --project` (the global one); `db migrate new <name>`; `db migrate up --confirm <name>... --yes`.

**Environment**: `ORVANO_URL`, `ORVANO_TOKEN`, `ORVANO_PROJECT`, `ORVANO_CONFIG_DIR`, `CI`. A flag beats its variable.

**Instance URL resolution**: `--url`, then `ORVANO_URL`, then the link file's `url`, then `default_url` in `credentials.json`; none gives exit `2` `cli.no_instance` ("run orvano login --url https://…"). A URL is normalized to `scheme://host[:port]` (lowercase host, default port dropped, a lone `/` path dropped). Credentials are keyed by that form. The resolver remembers where the URL came from.

**Token resolution**: `ORVANO_TOKEN`, then the saved token for the instance URL; none gives exit `3` `cli.not_signed_in`. Either is checked against `CliToken`'s shape before any call (`2`, `cli.token_unsupported`). `ORVANO_TOKEN` with a URL taken from the link file exits `2` `cli.no_instance` ("set ORVANO_URL"); a saved token is keyed by its URL, so a link file naming another host finds no token. A `401` `auth.cli_token_invalid` with a saved token keeps the file (logout removes it) and exits `3`.

**Opening the browser**: only when interactive, not `--no-browser`, and `verification_url`'s origin equals the instance URL. Started with `Process.Start` and an argument list, never a shell: `open <url>` on macOS, `xdg-open <url>` on Linux, `rundll32 url.dll,FileProtocolHandler <url>` on Windows. A failed launch (SSH, no `xdg-open`) is silent, since the code and URL are already printed.

**Files**:
- `credentials.json` in `ORVANO_CONFIG_DIR`, else `$XDG_CONFIG_HOME/orvano`, else `~/.config/orvano` (Linux and macOS), `%APPDATA%\orvano` (Windows). On Unix the folder is created with `UnixCreateMode` `0700` and the temp file with `FileStreamOptions.UnixCreateMode` `0600` (never a later `chmod`), so no moment exists with wider modes; an existing folder or file with wider modes gets a stderr warning, not an error. On Windows (and for `ORVANO_CONFIG_DIR` there) the profile's own ACLs apply and no mode is set. Written to a temp file in the same folder and renamed over the old one; two `login` runs at once: the last rename wins, accepted. Shape: `{"version": 1, "default_url": "...", "instances": {"<url>": {"token": "orl_...", "session_id": "ses_...", "account_email": "...", "expires_at": "...", "saved_at": "..."}}}`. An unreadable or wrong version file exits `1` `cli.config_invalid` naming the path. _Amended 2027-01-01: a change reads the file again and changes one entry while it holds `credentials.json.lock` (an empty owner only file that stays, waited for at most 5 seconds), so logins saved at the same time both stay. `logout` removes only the login it revoked, and when its request was sent but not answered its hint says the server may have revoked the login._
- Project root: from the working folder upwards, the first folder holding `.orvano/` or `orvano/`; none means the working folder.
- `.orvano/link.json`: `{"version": 1, "url": "...", "project_id": "prj_...", "project_name": "..."}`, with `.orvano/.gitignore` holding `*`.
- `orvano/migrations/<yyyyMMddHHmmss>_<name>.json`: `{"operations": [ ... ]}`, each operation exactly as spec 0028's request takes it. Sorted by name. Non `.json` files are ignored (feature 66 may add SQL previews beside them).

**Output**: human text uses the design system's voice (plain, second person, sentence case, no emoji) with no color. Errors print as:

```
Error: The plan does not fit the current schema. (db.migration_invalid)
  20261208120000_add_posts.json, operation 2, column: column_exists
Hint: Fix every entry in errors and send the request again.
Request: req_01JF...
```

With `--json`, success shapes:
- `login`: `{url, account: {id, email, name}, organization, role, access, session: {id, kind, expires_at, idle_expires_at}, saved, sessions_ended, token?}` (`token` only with `--print-token`).
- `logout`: `{url, revoked, removed}`.
- `whoami`: `{url, credential, account, organization, role, access, session, project}`.
- `link`: `{url, project: {id, name}, path}`.
- `db migrate new`: `{path, name}`.
- `db migrate up`: `{project, applied: [{file, migration_id, version, warnings, out_of_order}], schema_version}`; with `--dry-run`: `{dry_run: true, project, pending: [{file, operations}], sql, warnings: [{file, operation, kind, target, message}], confirm}`.
- `db migrate status`: `{project, schema_version, pending, migrations: [{file, state, out_of_order, migration_id, version, applied_at}], remote_only: [{migration_id, description, version, applied_at}]}`.

The device prompt with `--json` is one stderr line `{"user_code", "verification_url", "expires_at", "browser_opened"}`.

**CLI error codes** (`cli.`): `usage`, `input_required`, `no_instance`, `url_invalid`, `https_required`, `not_signed_in`, `token_unsupported`, `not_linked`, `project_not_found`, `migration_file_invalid`, `migration_exists`, `confirmation_required`, `config_invalid`, `network`, `timeout`, `login_expired`, `login_denied`, `instance_unclaimed`, `project_ambiguous`, `interrupted`, `unexpected`. Each has a fixed exit code (AC-8) and a hint. API errors keep the server's code.

**API client**: one `HttpClient` per run with the `User-Agent`, `Authorization: Bearer`, `Orvano-Project` when the command acts in a project, `Idempotency-Key` per change, `Orvano-Dry-Run: true` under `--dry-run` on server changes, the retry and timeout rules of AC-18. A non JSON or off shape answer is `cli.unexpected` (exit `1`) with the status and request ID. JSON goes through `CliJsonContext` (`System.Text.Json` source generation, `snake_case`, with Wire's ID converters and `Problem`).

**`db migrate up` precheck**: concatenate the pending files' operations in file order, remember each file's start index, send one dry run `migration.plan` (`description` "orvano db migrate up check", no `Idempotency-Key`, since a dry run writes nothing and a key would replay an old answer). Map `errors[].field` (`operations[n]...`) and `warnings[].operation` back to `<file>, operation <n - start>`. Then count each file's drops locally with spec 0028's `confirm` rule applied to that file alone (`<table>` for `drop_table`, `<table>.<column>` for `drop_column`; none for a table or column created earlier in the same file, none for a column of a table the same file drops), because a drop of a table an earlier pending file creates is free in the combined plan but not in its own file's plan. The names needed are the union. The combined plan is skipped when the pending files hold more than 500 operations together; the local count never is. A rename between files can still make a file's real plan ask for a name the check did not; then the run stops at that file with exit `8` and earlier files applied.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Start | `device_code`, `user_code` | `RandomNumberGenerator` (*Tokens and formats*) |
| Start | `verification_url` | `PublicUrl` plus `/console/device/` (no code) |
| Start | `expires_at`, `expires_in`, `interval` | The clock read once plus `Auth:CliLogins:Lifetime`; `Auth:CliLogins:PollInterval` |
| Start | `client_ip`, `user_agent` | `ITenantContext.ClientIp`; the `User-Agent` header cut to 512 |
| Start | Throttle count, `Retry-After` | Pending rows for the IP; the oldest one's `expires_at` minus now, rounded up, at least 1 |
| Read | `client_name`, `client_ip`, `created_at`, `expires_at` | The `auth.cli_logins` row |
| Read | `user_code` shown | The normalized input, formatted `XXXX-XXXX` (the row holds only its hash) |
| Approve, deny | `account_id`, actor, IP | The `SessionCaller`; `ClientIp` |
| Exchange | `token` | `CliTokens.Create()` (*Tokens and formats*) |
| Exchange | Session `expires_at`, `idle_expires_at` | The clock plus `Auth:CliSessions:Lifetime`; `last_seen_at` plus `Auth:CliSessions:IdleTimeout` |
| Exchange | `organization`, `role`, `access` | `IMembershipDirectory` and `pending_role`, as the session read (spec 0011) |
| Exchange | `sessions_ended` | The count of CLI logins the cap ended |
| CLI login caller | Actor, organization, role | `auth.accounts` via the session row; `IMembershipDirectory` on each request |
| CLI | Client name | `--name`, else `orvano CLI on ` plus `Environment.MachineName` |
| CLI | Instance URL, token, project | The resolution orders above |
| CLI | Version in `User-Agent` | The assembly's informational version (the `<Version>` of `Directory.Build.props`) |
| CLI | OS and architecture | `OperatingSystem` checks and `RuntimeInformation.OSArchitecture` |
| CLI | Migration file name | `DateTime.UtcNow` as `yyyyMMddHHmmss` plus the given name |
| CLI | Applied state of a file | `migration.list?status=applied` where `description` equals the file stem |
| CLI | `schema_version` | `schema.get`'s `version` |
| CLI | `confirm` needed | The precheck's `confirm` plus the local per file count, then each real plan's `confirm` |
| CLI | Project from a name | Exact, case sensitive `name` match over every page of `project.list` |
| CLI | Expiry notice | The saved `expires_at` (from the login or `whoami` answer's `session.expires_at`); `ORVANO_TOKEN` gets none until `whoami` reads it |
| Approval page | Account, role, your IP | `account.get_session`; `approver_ip` from `cli_login.get` |
| CLI | Exit code | The fixed map of AC-8 from the HTTP status, the error code, or the CLI's own error |

### Key invariants

- Neither the device code, the user code nor a CLI token is ever stored in plain text, logged, written to an event, an audit row or `core.idempotency_keys`.
- A CLI token exists only after a signed in person approved its request in the console, and it is handed out once.
- A CLI login carries exactly the role its account holds now, and reaches only `management` endpoints.
- Ending an account's sessions (sign out everywhere, password change, reset, deletion) ends its CLI logins in the same statement.
- With `--json`, stdout carries one JSON document on success and nothing else; the exit code alone tells success from failure.
- The CLI never prompts or opens a browser in non interactive mode, and `--dry-run` never changes anything.
- `db migrate up` applies nothing when its check fails or a confirmation the check found is missing. Past that point it stops at the first failure with earlier files applied, and a rerun skips them.
- A token is sent only to a URL the person chose (a flag, `ORVANO_URL`, `default_url`) or to a link file URL that already holds that saved token.
- The exchange is never retried after it was sent.

### Security model

- **Approval needs a console session and CSRF, and you type the code.** The page never takes a code from the URL, so a phisher's link cannot carry the phisher's code: you type the code your own terminal shows. It names the account and role you approve as, the request's IP next to yours, its age and its client name as plain text (bidi and control characters refused at start), so a request you did not make stands out. The client name is chosen by whoever started the request and proves nothing; the docs say so.
- **A CLI login is full console power** at the account's role (AC-4), chosen on purpose. Protect a CI secret holding one like the person's password; feature 38's agent tokens are the narrow one.
- **A cloned repository cannot steer the token**: the link file's URL never receives `ORVANO_TOKEN`, and a saved token goes only to its own URL.
- **Changing the password ends a pending approval**: the exchange refuses a request decided before the change, and ending an account's sessions deletes its approved requests first.
- **Guessing codes**: a user code lives 10 minutes (30 at most), is about 34.6 bits, and a signed in account gets 10 wrong lookups per 15 minutes; the start is capped at 10 pending per address (an IPv6 `/64`) and 1,000 per instance. The device code is 256 bits.
- **Transport**: start and exchange refuse plain HTTP off loopback; the CLI refuses `http://` URLs off loopback before sending anything.
- **The token at rest**: an owner only file (`0600` in a `0700` folder). It is as strong as your user account on that machine; the docs say so and point at `logout` and sign out everywhere.
- **Power**: a CLI login is the account's role, nothing more; a viewer stays a viewer. API keys never reach management endpoints (spec 0013 unchanged).
- **Revocation**: `orvano logout`, sign out everywhere, a password change or reset, removing the account. Listing and revoking single CLI logins in the console is a follow up.
- **Audit**: approve, deny, the exchange (`account.signed_in`, `via: cli`) and sign out are audited with the IP. Actions taken with a CLI login are audited as the account, like the console (telling the credential apart is a follow up).

### Configuration required

- `Auth:CliSessions:IdleTimeout` (1 to 90 days, default 30 days), `Auth:CliSessions:Lifetime` (1 to 365 days, default 90 days, at least the idle timeout), `Auth:CliSessions:MaxPerAccount` (1 to 100, default 20).
- `Auth:CliLogins:Lifetime` (2 to 30 minutes, default 10), `Auth:CliLogins:PollInterval` (1 to 30 seconds, default 5).

All `ValidateOnStart`. No new Compose variable and no secret.

### Observability

`Orvano.Auth` gains `orvano.auth.cli_logins` (counter, tag `outcome`: `started`, `approved`, `denied`, `exchanged`, `throttled`, `slow_down`). Logs: `Information` on approve, deny and exchange (account ID, client name, IP); `Warning` when the start or lookup throttle refuses. Never a code or token.

### Docs site

- `/docs/cli/quickstart/` (a CI token gets its own `--name`, such as `ci deploy`, so it stays recognizable; a self hoster behind a proxy sets `Api:TrustedProxies` so the start throttle sees real addresses): get the binary from the GitHub Release (feature 73 adds the package managers), `orvano login`, approving in the console, `orvano link`, `orvano db migrate new`, editing the file (the sample `20261208120000_add_posts.json`), `status`, `up` with a drop and `--confirm`, CI with `--print-token` and `ORVANO_TOKEN`, and `logout`.
- `/docs/cli/reference/`: global options and environment variables, non interactive mode, `--json` shapes and the error object, `--dry-run` per command, the exit code table, every `cli.` code with its hint, the server codes of this spec, the files and their locations, how a token is resolved, and the security notes.
- A "CLI" sidebar group after "Database"; the sidebar test updated.

### Critical test scenarios

- Happy path, server: start, read, approve with a console session, exchange, then call `project.list` with the token; events and audit rows present. Verifies **AC-1**, **AC-2**, **AC-3**, **AC-4**
- Exchange states: pending with `Retry-After`, a poll 1 second early accepted, a fast poll raising the interval to 10 then 15, denied then not found, expired (manual clock), a second exchange, two concurrent exchanges giving one token, a password change after approval giving `404`, a dry run on each state leaving the row unchanged. Verifies **AC-3**
- Codes: wrong code, the 11th miss throttled, a decided request read and decided (no miss counted), start throttled at 10 per IP and per IPv6 `/64`, a start dry run still throttled, a bidi override in `client_name` refused, HTTP off loopback refused, no plain code or token in any table, log, event, audit or idempotency row. Verifies **AC-1**, **AC-2**, **AC-3**
- CLI caller: a viewer refused a change, an account with no membership refused a role marked endpoint, a `client` and a `server` endpoint refused, `/v1/account` refused except read and sign out, sign out as a dry run ending nothing, no CSRF needed, the cookie winning over an `orl_` header, an `orl_` header ignored on an anonymous endpoint, idle and lifetime expiry (manual clock), a bad token answering `auth.cli_token_invalid`. Verifies **AC-4**
- Lifecycle: the 21st CLI login ends the least recently used one only (named in `ended_client_names`); 50 console sessions untouched; sign out everywhere, password change and reset end CLI logins and delete approved requests; trim by idle and by lifetime. Verifies **AC-5**
- Console page: signed out redirect and back, a `?code=` in the URL ignored, the account and role shown, typing the code, approve, deny, a refresh after a decision, expired code alert, axe and keyboard. Verifies **AC-6**
- CLI unit: output and exit code for every error class (each row of AC-8, parse errors included), `--json` on stdout only, error JSON on stderr, prompts on stderr with `--json`, non interactive detection, every command's `--dry-run`, URL and token resolution (`ORVANO_TOKEN` refused with a link file URL, a bad token shape refused before any call), the browser opened only for a matching origin, the files and their modes, migration file rules, precheck mapping and the local drop count (a drop of a table an earlier file creates), project names (none, one, several), retries and the idempotency key reuse, the exchange never retried after sending, the poll loop's deadline, `logout` with nothing saved. Verifies **AC-7** to **AC-18**
- CLI integration against the SDK test server: `login --token`, `whoami`, `link`, `new`, `up` (a create, then a drop refused without and applied with `--confirm`), `status` with an out of order and a remote only migration, `logout` then `whoami` exits `3`. Verifies **AC-11** to **AC-17**, **AC-19**
- Native binary: AOT publish with no warning, then `/check verify` drives the published binary against a real server, the browser approval included. Verifies **AC-7**, **AC-19**

### Handed to later specs

| Feature | What it takes from here |
|---|---|
| 38. Agent tokens | `ora_` joins `login --token` and `ORVANO_TOKEN` by prefix; a project bound agent token is the better CI credential and replaces `--print-token` in the docs; the audit tag that tells an agent apart |
| 66. Config as code | `orvano plan` and `apply` over `orvano.json`, writing into `orvano/migrations/` in this file format (and the SQL preview beside it); the same rules, files and exit codes |
| 67. Full CLI command set | Generated commands follow this spec's rules, output shapes, exit codes and `Core/` client; `orvano projects`, `platforms` and `keys` land there |
| 68. Local dev stack | `orvano dev` signs the CLI in to the local instance (a loopback URL needs no HTTPS) |
| 71. Project init | `orvano init` links through the same `.orvano/link.json` and writes `orvano.json` beside it. Done in [spec 0079](../0079-project-init-templates/index.md) (AC-5, AC-6) |
| 73. CLI distribution | Package managers ship this binary; `orvano --version` is unchanged |
| Console (later) | A list of your CLI logins with revoke one |

## Build plan

Ordered as a tracer bullet: task 1 is one thin thread from `orvano login` in a terminal, through the console approval, to a CLI command that runs with the new token; each later task thickens one strand.

1. The thread: `auth.cli_logins`, `kind` and `client_name` on `auth.account_sessions` in a regenerated `InitialAuth`; the codes and tokens; start, read, approve and exchange (pending and approved only); `CliTokenIdentifyStage` and the `Authorize` changes; `account.get_session` for a CLI login; `cli_login.approved` and `account.signed_in` with `via`; a bare `/console/device/` page with approve; the CLI's `Core/` (context, output, exit codes, API client, config store) and `login` (device flow) plus `whoami`; an integration test from start to a `project.list` call with the token, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-7**, **AC-11**, **AC-13**
2. Server hardening: deny, `slow_down`, expiry, the throttles, the per kind caps, sign out with a CLI login, the `/v1/account` refusals, the trim, settings, metrics, error codes, dry runs, the leak checks, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-5**
3. Console page complete: sign in redirect with `next`, details, deny, states and alerts, Playwright and axe tests, satisfies **AC-6**
4. CLI rules complete: `--json` everywhere, the error object, every exit code, non interactive detection, `--dry-run` per command, retries, idempotency keys, timeouts, `login --token` and `--print-token`, `logout`, the `Orvano.Cli.Tests` project with the reference rule case, satisfies **AC-7**, **AC-8**, **AC-9**, **AC-10**, **AC-11**, **AC-12**, **AC-13**, **AC-18**
5. `link` and `db migrate new|up|status`: project root, link file, migration files, status matching, the precheck, confirmation, apply and discard on failure, satisfies **AC-14**, **AC-15**, **AC-16**, **AC-17**
6. End to end and close: the SDK test server mints `cli_token`; the CLI integration suite and its CI wiring (`ci.yml`, `ci-changes.sh`); `ContractCases`, contract export and SDK regeneration; the docs pages, sample and sidebar test; the AOT publish check; the amendments in *Where this spec changes earlier documents*, satisfies **AC-19**

## Consequences

**Positive**:
- Nobody types a password into a terminal, and every CLI sign in leaves an approval in the audit log.
- One credential kind serves laptops and CI today, and the session machinery already ends it on every "sign out" path.
- Agents get one predictable contract: JSON on stdout, one error object, an exit code per action class, and a dry run for every command.
- Features 66 to 73 inherit a written rule set and a shared `Core/` instead of inventing their own.

**Negative / tradeoffs**:
- A CI token is a person's credential with that person's role (often admin), valid up to 90 days, until agent tokens arrive. A leaked CI secret acts as that person, members and instance settings included; sign out everywhere is the only quick kill switch until the console lists CLI logins. Rotation is a new `login --print-token` before the 90 days end (the CLI warns 7 days ahead).
- Typing the code is one more step than a prefilled link, the price of a real phishing check.
- The token sits in a plain file protected by file permissions only, not the OS keychain.
- `db migrate` tracks applied files by `description`, so a console migration given a file's exact name looks applied, and renaming a file after applying it makes it pending again.
- The precheck plan writes nothing but costs one extra request per `up`, and it is skipped above 500 pending operations. It cannot promise all or nothing across files: a failure only a real apply finds leaves earlier files applied.
- Two more anonymous endpoints, both throttled, and one more console page to keep accessible.
- `auth.account_sessions` now mixes two kinds; every query on it must say which.

**Neutral**:
- The `InitialAuth` baseline is regenerated and dev databases are recreated.
- `orl` joins the reserved secret prefixes.
- The CLI's response types are hand written until feature 67 generates them.

## Follow-up

- [ ] Apply the amendments in *Where this spec changes earlier documents* (in `/develop`'s close)
- [ ] `/sync`: the outbox exceptions and the `.IgnoresIdempotencyKey()` line in root `AGENTS.md`; `cli/AGENTS.md` (layout, rules, tests); `server/AGENTS.md` (the `CliLogins/` folder, settings, the `"cli_tokens"` limiter)
- [ ] A console list of your CLI logins with revoke one (needs a session list endpoint); until then sign out everywhere is the switch
- [ ] Tag actions taken with a CLI login in the audit log (feature 38 decides the actor shape for agents; CLI logins can follow it)
- [x] Feature 38: accept `ora_` in `login --token` and `ORVANO_TOKEN`, and move the CI docs to agent tokens
- [ ] OS keychain storage for the token, if people ask for it
- [ ] Narrow a CLI login (deny members, invitations and instance settings, or scopes) once feature 38 settles scopes for agent tokens
- [ ] Mark scope row 36 `· Beta` and run `/test` after `/check verify`
