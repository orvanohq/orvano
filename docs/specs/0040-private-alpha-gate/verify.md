# Verify: Private alpha gate · spec 0040 · updated 2026-12-09

_Steps derived from spec 0040 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): free ports 80, 443 and 3100, then run `tools/alpha-gate/local.sh up` from the checkout. It prints the `gate.ts run` line with the setup token. Keep a second terminal for `docker compose -p orvano-gate` and for `curl`. The live steps need the maintainer's go ahead: a new tag, a fresh server and its DNS name.

## The server script (local)

- [x] `local.sh up` builds both images as `0.3.0-gate.local`, the bundle, the npm `.tgz` and the CLI into the scratch folder, starts the stack under the project `orvano-gate` and prints the run line → AC-12
- [x] `<scratch>/server/.env` is mode `600`, holds `ORVANO_VERSION=0.3.0-gate.local`, the four appended values and `ORVANO_PUBLIC_URL=http://localhost`; no secret but the setup token was printed → AC-3
- [x] `<scratch>/server/digests.txt` lists both Orvano images, Postgres and Caddy (every image `docker compose config --images` names) → AC-3
- [x] Run `server-up.sh 0.3.0-gate.local --bundle … --domain http://localhost --dir <scratch>/server` again → it refuses (with the stack still up, the port check answers first: "port 80 is already in use") → AC-3
- [x] `server-up.sh 0.3.0-gate.local --domain http://example.com` → refused in one line before any download → AC-3
- [x] A bundle whose bytes differ from `SHA256SUMS` (the download path, with a stub `curl` serving the real bundle and a wrong sum: "does not match SHA256SUMS", exit 1, no folder and no container) → stops before writing anything → AC-3

## The gate run (local)

- [x] `gate.ts run --url http://127.0.0.1 …` and `--url http://example.com` → refused before any request → AC-4
- [x] The printed `gate.ts run` line → every step passes: preflight, claim, project, copy, cli, migrate, types, install, app, mcp, types_after, app_after; exit code `0` → AC-4 to AC-11
- [x] `report.md` and `report.json` list every step with its result and duration; `grep -E 'orl_|ora_|ork_|ors_|orvano_session='` on both finds nothing; `secrets.json` is mode `600` → AC-4
- [x] Run it again on the same server → the preflight fails with "this server is not fresh: reset it with server-up.sh --reset" → AC-5
- [x] The report's CLI step shows `orvano --version` printing `0.3.0-gate.local`; `<out>/cli-config` holds the CLI sign in, and `~/.config/orvano` is untouched → AC-7
- [x] `<out>/todo/package.json` depends on the `.tgz`, `next.config.ts` has no `transpilePackages`, and `node_modules/orvano` is a real folder, not a link → AC-9
- [x] The app step lists six passed `@gate` tests, the owner rule test among them, none skipped → AC-8, AC-9
- [x] The MCP step shows the dry run storing no plan, a plan with `destructive: false`, the apply, `priority` in `describe_schema`, one audit event naming `gate-agent`, and the revoke answering `204` → AC-10
- [x] `<out>/todo/orvano-types.ts` has `priority: "low" | "normal" | "high" | null;` and the app step after it passes again → AC-11

## The agent run (local)

- [x] `gate.ts token issue --out <run folder>` prints the `agt_` id and the token once, as the console does, for the maintainer to hand to the agent → AC-13
- [x] A coding agent with only `gate.ts mcp` and the goal "add an optional due date to the notes table" lists the tools, plans and applies a `datetime` column, and `describe_schema` shows it → AC-13
- [x] `gate.ts token revoke --out <run folder> --id agt_…` → `204`, and a later `gate.ts mcp list` with that token prints one line with `401` `agent_token.revoked` → AC-13
- [x] `docs/reviews/2026-12-09-gate-private-alpha-local.md` holds the report and the agent transcript, with no secret → AC-15
- [x] `local.sh down` → no `orvano-gate` container or volume is left, the scratch folder and the two image tags are gone → AC-12

## Known gaps page

- [x] `/docs/start/known-gaps/` is in the sidebar right after Install a release, and the docs home and Install a release link to it; `website/tests/docs.spec.ts` checks both and the page passes axe → AC-14
- [x] It lists the missing Phase 2 and 3 areas with their features, the rough parts (unsigned CLI, no install script, no upgrade or backup command, no stable API promise, one server only), and every unfixed problem a gate run found with its issue link → AC-14

## The live run (needs the maintainer)

- [x] `v0.3.0-alpha.3` (or later) is tagged on `main` after this feature merges, the release run is approved, and both GHCR packages pull with no login (tag on `6049ced`, [release run](https://github.com/orvanohq/orvano/actions/runs/48475247321) passed `Fresh server check`; npm and pub.dev hold 0.3.0-alpha.3) → AC-2
- [ ] A new Ubuntu 24.04 server (2 vCPU, 4 GB, Docker from Docker's apt repository only) with a new DNS name; never the netcup VPS → AC-1
- [ ] `server-up.sh 0.3.0-alpha.3 --domain <name>` brings it up with a trusted certificate → AC-3
- [ ] `gate.ts run --url https://<name> --version 0.3.0-alpha.3 --digests digests.txt` passes every step with the CLI from the release and `orvano` from npm → AC-4 to AC-11
- [ ] The agent run against it succeeds; the live report goes to `docs/reviews/<date>-gate-private-alpha-live.md`; scope row 41 is marked done → AC-13, AC-15
