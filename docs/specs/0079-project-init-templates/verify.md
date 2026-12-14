# Verify: Project init and templates · spec 0079

These steps run the `orvano` binary against a real Orvano. You may start the SDK test server first (`dotnet run --project tools/Orvano.SdkTestServer`, needs Docker), build the CLI (`dotnet build cli/Orvano.Cli`), set `ORVANO_CONFIG_DIR` to an empty folder, and sign in with `cli_token_init` from `.sdk-test-server.json` (`orvano login --url <url> --token -`). Work in a scratch folder outside the checkout. Each step names the acceptance criteria it checks.

## A new project from a template

- [x] `orvano init next-app --new-project verify-next-<n> --template next --agent --editor claude,codex,cursor,copilot,gemini --no-input --json` → exit `0`, `project.created` true, every file `created`: the link, `orvano.json`, the 12 template files, `AGENTS.md`, `CLAUDE.md` and the five settings files; `.env.local` holds the server and the new `prj_` ID; the notices say skills are not installed yet and that `orvano` is not on the PATH → AC-1 to AC-8, AC-12 to AC-14, AC-17, AC-23
- [x] The settings files: `.mcp.json` and `.cursor/mcp.json` `mcpServers.orvano` `{command, args}`, `.vscode/mcp.json` `servers.orvano` with `type: stdio` first, `.codex/config.toml` the three lines of *Editors*, `.gemini/settings.json` the entry plus `context.fileName` `["AGENTS.md", "GEMINI.md"]`; no token, key or project ID in any of them → AC-14, AC-16, AC-17
- [x] `orvano mcp --dry-run` in `next-app/` (where the editor starts it) → serves the new project on the test server through the link; nothing issued → AC-14
- [x] Install the local SDK (`pnpm pack` in `sdks/ts/orvano`, `npm install <tgz>`), `next build` → builds; `next start -p 3471`, then in a browser sign up at `/sign-in` → "Signed in as …" on the home page; Sign out → "You are signed out." → AC-10
- [x] `InitIntegrationTests` covers the rest live: `plan --check` exit `0` after init, the rerun all `unchanged`/`kept` with the same project, a conflict exit `7` with nothing written, the `dart` template's `dart format`, `dart analyze` and its first call `sign-up` ("Signed in as"), the `flutter` template's `orvano_options.dart`, `next build`, and no token in any written file or output → AC-6, AC-9, AC-10, AC-24, AC-26
- [x] `templates/ci/render.sh flutter <dir>` then `flutter pub get`, `dart format --set-exit-if-changed`, `flutter analyze --fatal-infos`, `flutter test` → clean, 2 tests pass; the same for `dart` with `dart analyze` and `dart test` → AC-26

## Agent setup on an existing project

- [x] `orvano init remote-app --project <id> --agent --editor claude,cursor,copilot,codex,gemini --mcp remote` → `.mcp.json` `{type: http, url}`, Cursor `{url}`, VS Code `{type: http, url}`, Codex `url = "<instance>/mcp"`, Gemini `{httpUrl}`, all at `<instance>/mcp`; the notice "The settings name http://127.0.0.1:…/mcp, which only this machine or network reaches." → AC-14
- [x] A `.vscode/mcp.json` with a `//` comment and `--editor copilot` → "Skipped .vscode/mcp.json: it has comments or is not plain JSON, so add this entry by hand:" then the whole entry; the file keeps its bytes → AC-15, AC-23

## Refusals

- [x] A folder holding `app` as a link to a folder outside, then `--template next` → exit `6` `cli.unsafe_path` naming `app`, nothing written (no `.orvano/`), the outside folder still empty → AC-20, AC-21
- [x] `ORVANO_TOKEN=<agent token> orvano init agent-app --new-project nope --json` → exit `4`, `cli.agent_token_not_allowed`, hint "Sign in as a person to create a project." → AC-4
- [x] `--dry-run` with `--new-project` → "Would create the project …", each file "Would create", `orvano.json` with "(the new project's setup)", the last line "Dry run: nothing was created or written.", and no folder made → AC-22

## Release mirror and CI

- [x] `.github/scripts/release-templates.sh build 0.3.0-alpha.1 <out>` → `agent`, `dart`, `flutter`, `next`, `README.md`, `LICENSE` (the CLI's MIT license, so the push keeps one) and `manifest.json` with 37 files and their hashes; an out dir inside the checkout is refused and left absent → AC-25
- [x] `actionlint` on `release.yml` and `ci.yml` → clean; `Publish` has one App token for `homebrew-tap,scoop-bucket,templates`, checks the templates repo before publishing, and pushes only with `cli_channels == 'true'` and a successful release; `release-test.sh` drives the preflight, push and rerun against a fake `gh` (321 passed); the live repo answers read only as public, `main`, holding `README.md` and `LICENSE` → AC-25, AC-26
- [x] `ci-changes.sh` maps `templates/next/*` to dotnet, sdk_integration and release, `templates/flutter/*` also to flutter, and `templates/AGENTS.md` to nothing → AC-26

## Docs

- [x] `/docs/cli/init/` ("Start a project") sits after "CLI quickstart" in the sidebar with the `.mcp.json` sample (checked against what init writes by `AgentFilesTests`); `/docs/cli/reference/` lists `orvano init`, `cli.unsafe_path` and `cli.write_failed`; the quickstart and `/docs/start/local-mcp/` point to it; `pnpm --filter @orvano/website lint`, `build` and the Playwright and axe suite pass (104 tests); the server's `DocsPackTests` pass with the new page → AC-27

## Acceptance criteria coverage

- AC-1 to AC-9, AC-9a, AC-12, AC-13, AC-20 to AC-24 over a fake API: `InitCommandTests`; the write rules of AC-20: `FilePlanTests`
- AC-8, AC-10, AC-11: `ProjectTemplatesTests`, and live above
- AC-14 to AC-17, AC-19: `AgentFilesTests`, and live above
- AC-18: the skills seam (`InitSkills`) calls spec 0078's `SkillInstaller.Run`; `InitCommandTests` checks the skills, the second `AGENTS.md` block and a write failure that ends `init` after its files (wired with spec 0078's pull request)
- AC-25: `release-test.sh`; AC-26: `InitIntegrationTests` and the `flutter` job step; AC-27: the docs suite
