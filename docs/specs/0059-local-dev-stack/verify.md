# Verify: local dev stack · spec 0059

You can run these on a Mac or Linux machine with Docker and nothing Orvano related running. Build the images and the CLI from the checkout first, with a tag of your own so nothing collides:

```bash
ORVANO_VERSION=0.3.0-dev.f68 POSTGRES_PASSWORD=unused ORVANO_EXECUTOR_TOKEN=unused \
  docker compose -p orvano-f68build -f deploy/compose.yaml -f deploy/compose.build.yaml build orvano orvano-executor
dotnet publish cli/Orvano.Cli -c Release -r osx-arm64 -o /tmp/f68/bin
export ORVANO_CONFIG_DIR=/tmp/f68/config PATH=/tmp/f68/bin:$PATH
```

`ORVANO_CONFIG_DIR` keeps your own saved logins out of the run. Each step names the acceptance criteria it exercises. The unit suites (`DevTests`, `DevAssetTests`, `SetupTests`, the console's `local-dev.spec.ts`) cover the refusals and edge cases a real run cannot reach easily; they are listed at the end.

## First start

- [x] `orvano dev --name f68 --port 7481 --image-tag 0.3.0-dev.f68 --dry-run` prints the files, the Compose command and every seed step, and writes nothing (no `dev/f68/` folder) → AC-19
- [x] `orvano dev --name f68 --port 7481 --image-tag 0.3.0-dev.f68` from nothing exits `0`; Compose progress goes to stderr; the summary names URL, console, inbox, admin, the password once and the project → AC-1, AC-8
- [x] `docker compose -p orvano-dev-f68 ps` lists the six services healthy; only caddy publishes, on `127.0.0.1:7481` → AC-1, AC-9
- [x] `config/dev/f68/` is mode `0700`, `.env` and `state.json` `0600`; `.env` holds four random secrets, the port, the instance `devf68` and a pool from `10.214.0.0/16` up → AC-4, AC-11
- [x] `orvano --url http://localhost:7481 whoami` works with the saved `orl_` token, as the admin; `default_url` is set → AC-6
- [x] `curl -H 'Host: evil.example' http://127.0.0.1:7481/v1/setup` → `421`; `GET /v1/setup` → `{"claimed":true,"local_dev":true}` → AC-9, AC-10

## Console and inbox

- [x] The console at `http://localhost:7481/console/` shows the Local dev badge and Inbox link on sign in; signing in with the shown password works; the badge is in the top bar → AC-5, AC-10
- [x] `/mail/` opens Mailpit; a console password reset email arrives there with a link on `http://localhost:7481` → AC-7, AC-9
- [x] The docs sample `local-dev-inbox.ts` signs a user in with a code read from the inbox → AC-7, AC-20

## Stop, start again, status, logs

- [x] `orvano dev stop --name f68` → containers and networks gone, volumes kept; a second `stop` says it is not running and exits `0` → AC-15
- [x] `orvano dev --name f68 --image-tag 0.3.0-dev.f68` again → the same admin, login and project, no password shown, nothing seeded again → AC-15
- [x] `orvano dev status --name f68 --json` → `running`, every service, no password; `--show-password` shows it → AC-16
- [x] `orvano dev logs --name f68 orvano --tail 5` and `--json` → lines from orvano only → AC-17
- [x] Ctrl+C during `up` → exit `130`; containers Compose had started stay; `up` again carries on → AC-19

## Reset

- [x] `orvano dev reset --name f68` without a terminal → exit `8` `cli.confirmation_required`; with `--yes` → containers, volumes, networks and the `dev/f68` folder gone, the saved token and `default_url` removed, the built images still there → AC-18

## Findings of the first run (2026-12-12, macOS 15, Docker Desktop 28.1.1, Compose 2.35.1)

- Fixed: `Host: evil.example` reached orvano with `200`. Caddy orders `respond` after `handle`, so the catch all `handle` ran first and the 421 never fired (AC-9). The dev Caddyfile now puts the refusal and the proxies in one `route` block, in written order; `DevAssetTests` pins the order and the smoke test runs a real Caddy on the dev Caddyfile (loopback names reach the proxy, any other host, `/mail/` included, gets `421`). After the fix the live stack answers `421` to `evil.example` and `200` to `localhost`.
- Fixed: the docs sample read only the `default` stack; it now takes a stack name (`node local-dev-inbox.ts f68`), and signed a user in with a code from the inbox.
- Not a spec gap, noted: Compose recreates a container only when its configuration changes, so a changed `dev.Caddyfile` (only possible between two development builds of the same version) takes effect after `orvano dev stop` and `up`, not on a plain `up`. Released CLIs change version, which needs a reset anyway (AC-14).
- A Ctrl+C (SIGINT to the process group, as a terminal sends) two seconds into `up`: exit `130`, `cli.interrupted`; Compose left the containers it had started running and the rest created; the next `up` finished with all six healthy.
- Sign in to the console over plain `http://localhost` worked in the Chromium based built in browser.

## Proven by the automated suites

- Docker missing or Windows containers, Compose older than 2.24.4, a busy port, a busy stack, bad options, the version and image checks, a lost state folder, a refused password sign in, the environment scrub and the logs parsing: `cli/Orvano.Cli.Tests/DevTests.cs` → AC-2, AC-2a, AC-3, AC-4, AC-5, AC-6, AC-14, AC-16, AC-17, AC-19
- The embedded files match `deploy/`, and the production files hold no dev setting: `DevAssetTests.cs` and the smoke test's dev layer step → AC-12, AC-13
- `local_dev` false by default, true with `Api:LocalDev`: `SetupTests` → AC-10
- The badge shows only when `local_dev` is true, in the top bar and on the entry screens, and passes axe in both themes: `console/tests/local-dev.spec.ts` → AC-10
- The docs page, its sample compiling, the reference rows and the sidebar: `samples:check` and `website/tests/docs.spec.ts` → AC-20
