# The private alpha gate

This folder runs the gate that closes Phase 1 ([spec 0040](../../docs/specs/0040-private-alpha-gate/index.md)). The idea: a tagged release comes up on a fresh server with Compose, and a todo app runs against it through the published SDK. The todo app is a copy of the Next.js sample, with sign in, a `notes` table with owner rules, and typed models. Then a coding agent adds a column through MCP. Everything comes from published artifacts: the deploy bundle and CLI from the GitHub Release, `orvano` from npm, the images from GHCR.

| File           | What it does                                                                                                                                                                                                                                                                                               |
| -------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `server-up.sh` | Runs on the server. Downloads and checks the bundle, writes `.env` with new secrets, starts Compose, waits for `/healthz`, writes the image digests and prints the setup token once. `--reset` removes it all again.                                                                                       |
| `local.sh`     | `up` builds this checkout as version `0.3.0-gate.local` (images, bundle, npm package, CLI) and runs `server-up.sh` against `http://localhost`. `down` removes it.                                                                                                                                          |
| `src/gate.ts`  | Runs from your own machine. `run` does every step (preflight, claim, project, CLI, migration, types, the app tests, the MCP step, the types and tests after it, the Flutter app) and writes `report.md`, `report.json` and `secrets.json`. `mcp` and `token` let a coding agent take the MCP step by hand. |

## Run it locally first

You need Docker, Node 26, pnpm, the .NET 10 SDK and ports 80, 443 and 3100 free.

```bash
tools/alpha-gate/local.sh up
```

It prints the exact `gate.ts run` line to use, with the setup token. Run it, then read `alpha-gate-<version>-<time>/report.md`. Afterwards, run `tools/alpha-gate/local.sh down`.

The last step makes a small Flutter app from `flutter/` that depends on `orvano_flutter`, signs a user up, writes a row, reads it back and signs out (spec 0102). It needs Flutter 3.44 or newer. Without it the report says _skipped_ with the reason and the gate can still pass; `--require-flutter` makes that a failure. `--flutter-sdk <folder>` takes the Dart packages from a folder instead of pub.dev, and `local.sh` prints it for you.

## On every release

`release.yml` runs the gate by itself (spec 0102): the job `Gate app` starts the published release on a runner after `Publish`, and a dry run does the same with a stack built from the checkout. Both pass `--require-flutter` and upload only `report.md`, `report.json` and `digests.txt`. They run on `http://localhost`, so a real domain, HTTPS and a coding agent stay in the live run below.

## The live run (a maintainer, after a release)

1. Tag the release and approve it (`RELEASING.md`). Its images must be public in GHCR.
2. Create a fresh server: Ubuntu 24.04, at least 2 vCPU and 4 GB memory, Docker Engine and the Compose plugin from Docker's apt repository, ports 22, 80 and 443 open. Never reuse a server that runs anything else.
3. Point a new DNS name at it, for example `gate-<date>.orvano.example.com`.
4. On the server, copy `server-up.sh` over and run it:

   ```bash
   bash server-up.sh 0.3.0-alpha.3 --domain gate-<date>.orvano.example.com
   ```

   Keep the setup token it prints. Copy `digests.txt` back to your machine.

5. On your machine, from this checkout:

   ```bash
   ORVANO_GATE_SETUP_TOKEN=<token> node tools/alpha-gate/src/gate.ts run --url https://gate-<date>.orvano.example.com --version 0.3.0-alpha.3 --digests digests.txt
   ```

6. The agent run: issue a token, give a coding agent the goal "add an optional due date to the notes table" and only `gate.ts mcp`, save what it does, then revoke the token.

   ```bash
   node tools/alpha-gate/src/gate.ts token issue --out <run folder>
   ORVANO_AGENT_TOKEN=ora_... node tools/alpha-gate/src/gate.ts mcp --url https://gate-<date>.orvano.example.com list
   node tools/alpha-gate/src/gate.ts token revoke --out <run folder> --id agt_...
   ```

7. Commit `report.md` plus the agent transcript as `docs/reviews/<date>-gate-private-alpha-live.md`. Check it holds no secret. Add every unfixed problem to the known gaps page.
8. Delete the server and its DNS name, or run `server-up.sh --reset` if you keep the machine.

`secrets.json` in the run folder holds the admin password and session. The run folders are git ignored; delete them when you are done.
