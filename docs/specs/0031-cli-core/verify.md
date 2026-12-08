# Verify: CLI core · spec 0031 · updated 2026-12-08

_Steps derived from spec 0031 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once: run the stack (`dotnet run --project server/src/Orvano.AppHost`) with the console built, claim the instance, and create a project. Publish the native binary (`dotnet publish cli/Orvano.Cli -c Release -r <rid> -o <dir>`) and run every CLI step with that binary, in an empty folder, with `ORVANO_CONFIG_DIR` pointing at a fresh temp folder so your own credentials are untouched. Server calls go with `curl`; console steps in a real browser.

## Server: the CLI sign in

- [x] `POST /v1/account/cli_logins` with `{"client_name": "orvano CLI on mbp"}` → `200` with a 43 character `device_code`, a `XXXX-XXXX` `user_code` from `BCDFGHJKLMNPQRSTVWXZ`, `verification_url` `<public url>/console/device/` with no code, `expires_in: 600`, `interval: 5`; the `auth.cli_logins` row holds only hashes; no event. A name with a control or bidi character, or 101 characters → `400`. The 11th pending start from one address → `429` `auth.cli_login_throttled` with `Retry-After` → AC-1
- [x] With a console session: `GET /v1/account/cli_logins/bcdf ghjk` (any case, dashes or spaces) → `200` with `client_name`, `client_ip`, `approver_ip`, `status: pending`; approve without `Orvano-Csrf` → `403`; with it → `200` `status: approved`, a `cli_login.approved` event and audit row; a second decision → `409` `auth.cli_login_decided`; an unknown code 11 times → the 11th answers `429` → AC-2
- [x] Exchange while pending → `409` `auth.cli_login_pending` with `Retry-After: 5`; two polls a second apart → `429` `auth.cli_login_slow_down` with `Retry-After: 10`; after approval → `200` with an `orl_` token and `session.kind: cli`, `csrf_token: null`, one `account.signed_in` (`via: cli`) with its audit row; the same device code again → `404`; a denied request → `403` `auth.cli_login_denied` → AC-3
- [x] `GET /v1/projects` with `Authorization: Bearer orl_…` → `200`, no CSRF or Origin needed; a `client` or `server` endpoint → `403` `auth.forbidden`; `GET /v1/account/sessions` → `403`; `GET /v1/account/session` → the body with `kind: cli`; a viewer's change → `403` `auth.role_required`; a made up `orl_` token → `401` `auth.cli_token_invalid` with `WWW-Authenticate: Bearer error="invalid_token"` → AC-4
- [x] `DELETE /v1/account/session` with the token → `204`, `account.signed_out`, the token then answers `401`; with `Orvano-Dry-Run` → the envelope and the token still works → AC-4
- [x] 21 CLI logins for one account → the 21st exchange ends the least recently used, `sessions_ended: 1`, `ended_client_names` names it; the console session stays signed in; sign out everywhere ends every CLI login → AC-5
- [x] Console: `/console/device/` signed out → the sign in page, then back; signed in → "Approving as `<email>` (`<role>`)" and "Not you? Sign out"; `?code=BCDFGHJK` leaves the field empty; type the code → client name, both addresses, "started … ago", the role line, Approve and Deny; approve → "CLI sign in approved" and "You can close this tab"; an unknown code → an alert; the whole flow by keyboard alone; axe clean → AC-6

## CLI: the rules every command follows

- [x] `orvano --help` lists `login`, `logout`, `whoami`, `link` and `db`; the publish printed no IL or AOT warning; `whoami --json` puts one JSON document on stdout and nothing on stderr; a failure with `--json` puts nothing on stdout and one JSON error object on stderr; no output holds `\x1b` → AC-7
- [x] Exit codes: not signed in → `3` `cli.not_signed_in`; a bad flag → `2` `cli.usage`; a viewer running `db migrate up` → `4` `auth.role_required`; `--project prj_<unknown>` → `5` `cli.project_not_found`; a migration file with a bad operation → `6` with the file and operation named; an unconfirmed drop → `8`; a stopped server → `9` `cli.network`; Ctrl+C during `login` → `130` → AC-8
- [x] `login` with `CI=true` → `2` `cli.input_required` before any request; `link` with stdin not a terminal and no `--project` → `2` `cli.input_required` naming `--project`; `--json` alone still prompts on stderr → AC-9
- [x] `--dry-run --json` on `login`, `logout`, `logout --local`, `link`, `db migrate new` and `db migrate up` → each result has `"dry_run": true` and nothing changed (no credential saved or removed, no link file, no migration file, nothing applied, the token still works) → AC-10

## CLI: the commands

- [x] `orvano login --url <url>` from a terminal → prints the code, opens the browser on `/console/device/`; approve in the console → the CLI prints the account and organization, `credentials.json` is `0600` in a `0700` folder with the token under the URL and `default_url` set; denying instead → `3` `cli.login_denied`; letting it expire → `3` `cli.login_expired` → AC-11
- [x] `login --print-token --name "ci deploy"` → the token on stdout, nothing saved; `login --token <it>` → saved; `echo <it> | orvano login --token -` → saved; `--token ork_…` → `2` `cli.token_unsupported` with no request sent; `ORVANO_TOKEN` set with only a link file naming another URL → `2` `cli.no_instance` → AC-12
- [x] `logout` → `revoked: true, removed: true`, then `whoami` → `3`; `logout` against a stopped server → `9` with the `--local` hint and the file kept; `logout --local` → removed with no request; `logout` with nothing saved → `0`; `whoami` → URL, `credential: stored`, account, organization, role, session times and the linked project → AC-13
- [x] `orvano link` from a terminal → a numbered list, pick one → `.orvano/link.json` and `.orvano/.gitignore` (`*`); `--project <name>` → links by exact name; a name two projects share → `2` `cli.project_ambiguous`; a project command in an unlinked folder → `2` `cli.not_linked` → AC-14
- [x] `db migrate new add_posts` → `orvano/migrations/<UTC stamp>_add_posts.json` holding `{"operations": []}`; the same second again → `2` `cli.migration_exists`; `new Add-Posts` → `2` `cli.usage` → AC-15
- [x] `db migrate status` → each file `applied` (migration ID, version, time) or `pending`; a pending file older than an applied one → `out_of_order`; an applied migration with no file → `remote_only`; a file named `x.json` or holding `[]` → `2` `cli.migration_file_invalid` naming it → AC-16
- [x] `db migrate up` with the sample `20261208120000_add_posts.json` → applied, the tables exist; a file dropping a column → `8` with the exact `--confirm` command, nothing applied; that command → applied; a pending file with no operations → `2`; `--dry-run` → SQL, warnings and `confirm`, nothing applied; a file that fails at run time → earlier files stay applied, the failed plan is discarded, a rerun carries on → AC-17
- [x] Every request carries `User-Agent: orvano-cli/<version> (<os>; <arch>)`; `POST` and `DELETE` carry an `Idempotency-Key` except the start, the exchange and the precheck plan; a server that answers `503` then `200` → the CLI retried with the same key → AC-18
- [x] `contract export --check` and `generate --check` pass; the management SDK has `cliLogin` and the public SDKs gained no operation; `dotnet test --project cli/Orvano.Cli.Tests` passes, and with `tools/Orvano.SdkTestServer` running the integration class runs (not skipped); the docs build shows a CLI group after Database with the quickstart and reference → AC-19

## Value sourcing

- [x] `device_code`, `user_code` and the token → `RandomNumberGenerator`; the row holds the SHA-256 of the device code bytes and `IKeyedHash` of the user code
- [x] `verification_url` → `Api:PublicUrl` plus `/console/device/`
- [x] The session's `expires_at` and `idle_expires_at` → the clock plus `Auth:CliSessions:Lifetime` and `IdleTimeout`
- [x] The CLI's client name → `--name`, else `orvano CLI on <host name>`
- [x] A file's applied state → `migration.list?status=applied` where `description` equals the file name without `.json`
- [x] The names to confirm → the check's `confirm` plus the local count per file, then each real plan's `confirm`
