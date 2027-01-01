# 0079. Project init and templates: `orvano init` links a folder, writes `orvano.json`, starts from an embedded template and sets an agent up

**Date**: 2026-12-14
**Status**: Accepted

## Summary

`orvano init` is the one command that turns a folder into an Orvano project folder. It picks a project (or creates one), links the folder the way `orvano link` does, and writes `orvano.json` with exactly what `orvano pull` would write, so `orvano plan` is clean from the first minute. `--template next|flutter|dart` adds a small working app on the matching SDK; the templates are written in this repo under `templates/`, built into the CLI binary (so `init` works offline and always matches the CLI's version) and copied to the public `OrvanoHQ/templates` repo by each release. `--agent` writes an `AGENTS.md` section, the MCP settings for each detected editor pointing at `orvano mcp` (no token is ever written), and installs the skills through feature 70's installer. Nothing a person wrote is overwritten without `--force`.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Requirements

**User stories**:
- As a developer starting a new app, I want `orvano init --template next` to give me a linked folder and a running app that signs a user in against my project, so that I start from working code, not a blank page.
- As a developer with an existing repo, I want `orvano init` to link it and write `orvano.json` without touching my files, so that I can adopt config as code in one step.
- As a developer using Claude Code, Cursor, VS Code, Codex or Gemini CLI, I want `orvano init --agent` to set my editor up (MCP server, `AGENTS.md`, skills) with no token pasted anywhere, so that my coding agent can build on Orvano right away.
- As a coding agent, I want `init` to run with no prompt (`--no-input`, `--json`) and tell me exactly which files it wrote and what to run next, so that I can set a project up on my own.
- As the maintainer, I want the templates to live in this repo, be built and run in CI, and be mirrored to the public `templates` repo by the release, so that a template never breaks unseen and the public copy always matches a CLI version.

**Acceptance criteria** (the contract, each checkable on its own):

*Command and checks*

- **AC-1** (flags): `orvano init [<folder>] [--new-project <name>] [--template next|flutter|dart] [--agent] [--editor <name>]... [--mcp local|remote] [--force]` with the global options of spec 0031 (`--url`, `--project`, `--json`, `--dry-run`, `--no-input`). Before any call or any write it checks: `--template` is one of `next`, `flutter`, `dart` (else exit `2` `cli.usage`, the detail listing the three); every `--editor` value (repeatable, and each may be a comma separated list) is one of `claude`, `codex`, `cursor`, `copilot`, `gemini` (else `cli.usage`); `--editor` and `--mcp` are given only with `--agent` (else `cli.usage`, hint "Add --agent."); `--project` and `--new-project` are not both given (else `cli.usage`); `<folder>` (default the working folder, relative to it) is not an existing file (else `cli.usage`). Prompts follow spec 0031's rule (`CliContext.Interactive`: a terminal on stdin, no `--no-input`, no `CI`; `--json` alone does not stop them, and they go to stderr).
- **AC-2** (root): the project root is `<folder>` itself, never a folder found by searching upwards (`ProjectRoot.Find` is not used): the link file, `orvano.json`, `orvano/migrations/`, the template and the agent files all go there. The folder is created when missing (not in a dry run). The instance URL is resolved by spec 0031's rules (`ResolveInstance`) with the link file read from this root, so `ORVANO_TOKEN` is still never sent to a URL that only a link file names; every later comparison with "the instance URL in use" means that result. When a folder above the root is itself a project root (it holds `.orvano/`, `orvano/` or `orvano.json`), `init` prints the notice "<path> is already an Orvano project folder. This folder becomes a separate one; commands run inside it use its own link and orvano.json." and goes on.
- **AC-3** (sign in): the credential is resolved by spec 0031's rules; none is exit `3` `cli.not_signed_in` with the hint to run `orvano login --url <url>` first. `init` never starts a sign in itself.

*Project and link*

- **AC-4** (pick or create): the project comes from, in order: `--new-project <name>`; `--project` or `ORVANO_PROJECT` (an existing project, matched by spec 0031 AC-14's rules: `prj_` ID among your projects, or an exact name; none is `cli.project_not_found`, several `cli.project_ambiguous`); the root's link file when its `url` equals the instance URL in use (a rerun keeps its project; a project ID no longer in `project.list` is exit `5` `cli.project_not_found` with the hint "The linked project is gone or you lost access. Pass --project or --new-project."); otherwise, when interactive, a numbered list of your projects with a last entry "Create a new project", whose name is asked with the root folder's name as the default (*Names*; a name the server refuses is shown with its detail and asked again, and the third refusal ends the run with that server error); otherwise exit `2` `cli.input_required` naming `--project` and `--new-project`. `--new-project <name>` (or the picker's create) reuses the project when the root's link file, at the instance URL in use, names a project of exactly that name that `project.list` still has (so a rerun after a failure never makes a second project); otherwise it is created with `project.create` (developer role) at the point AC-21 names, and a `409` `project.name_taken` is exit `7` with the server's code and hint. An agent token always uses its own project (another given project is `cli.project_mismatch`), and `--new-project` with an agent token is exit `4` `cli.agent_token_not_allowed`.
- **AC-5** (link): `init` writes `.orvano/link.json` and `.orvano/.gitignore` exactly as `orvano link` does (`ProjectRoot.WriteLink`), right after the project is known (for a created one, right after the create, before any read of it). The same content is `unchanged`. A link file naming another project or another URL is a conflict like AC-9's (`orvano.json` and the migrations may belong to that project): exit `7` `cli.file_exists` naming `.orvano/link.json`, with the hint "This folder is linked to <name> (<id>) on <url>. Run orvano link to point it elsewhere, or pass --force.", unless `--force`, which replaces it (`replaced`).

*`orvano.json`*

- **AC-6** (config): when the root has no `orvano.json`, `init` writes exactly what `orvano pull` writes for that project (spec 0075 AC-25: `ProjectState.ReadAsync` over every section as the credential, `ConfigExport.Build`, `ConfigExport.Write`), and writes the applied migrations into `orvano/migrations/` as `orvano db pull` does (never replacing a migration file that exists). So `orvano plan` right after `init` shows no change. For a project `init` just created, the same reads run against the new project. Sections the credential cannot read are skipped and reported as `pull` reports them. No second format and no other writer of `orvano.json` exist.
- **AC-7** (existing config): an existing `orvano.json` is kept and reported `kept` with the notice "Kept orvano.json. Run orvano plan to compare it with the project, or orvano pull to replace it.", and no migration is pulled. With `--force` it is replaced as AC-6 writes it (`replaced`), and the migrations are pulled as AC-6 says. Sections the credential cannot read (an agent token, a viewer) are skipped and reported in `config.skipped` as `pull` reports them; the file is still written.

*Templates*

- **AC-8** (template files): `--template <name>` writes the files of `templates/<name>/` as embedded in the binary (*Template layout*): a name starting `dot_` is written with a leading `.` instead, a name ending `.tmpl` has its placeholders filled (*Placeholders*) and is written without the `.tmpl` ending, every other file is written byte for byte. Files are written in ordinal path order. The written files never include `orvano.json`, `.orvano/` or `orvano/migrations/` (the template layout test refuses them).
- **AC-9** (conflicts): before any call that changes something (the create of AC-4) and before any write, `init` renders every template file. A target path that exists with exactly the bytes `init` would write is `unchanged`. When the project does not exist yet, a file whose render holds `{{project_id}}` cannot be equal, so an existing one is a conflict. Any other existing target (a different file, a folder, a link) is a conflict, except `.gitignore` (AC-9a): without `--force`, `init` exits `7` `cli.file_exists` listing every conflicting path (up to 20, then "and <n> more") with the hint "Move those files, or pass --force to replace them. To link again or set up an agent only, run orvano init without --template." and writes nothing, creates nothing and links nothing. With `--force`, a conflicting file or link is replaced (`replaced`); a conflicting folder still stops the run with `cli.file_exists`. So a rerun with `--template` is quiet only while the template's files are as `init` wrote them; once you edit them, run `init` without `--template`. _Amended 2027-01-01: a plain file where a folder is needed (such as `.cursor`) is found with the other conflicts, before a project is made, as `cli.file_exists`._
- **AC-9a** (`.gitignore`): an existing `.gitignore` is never a conflict. The template's lines it lacks (compared trimmed, ignoring empty lines and comments) are appended after one empty line under the comment `# Added by orvano init (<template>)` (`updated`); none missing is `unchanged`. The file keeps its line ending style.
- **AC-10** (the three templates): each is a minimal working app on the matching SDK, signed in by email and password against the linked project, with a `README.md` that says how to run it (*Templates*):
  - `next`: Next.js 16 App Router on `orvano` and `orvano/next`: the cookie refresh proxy, a home page (a Server Component) that shows the signed in user's email or a link to sign in, a sign in page with password sign up and sign in as Server Actions, and sign out. `.env.local` holds `NEXT_PUBLIC_ORVANO_URL` and `NEXT_PUBLIC_ORVANO_PROJECT`.
  - `flutter`: a Flutter app on `orvano_flutter`: `OrvanoFlutter.initialize` with the values from `lib/orvano_options.dart`, a sign in screen (password sign up and sign in), a home screen with the user's email and sign out, and a widget test. No platform folders: the next steps run `flutter create --platforms=android,ios .`, which adds them and keeps the template's files. On Android, a `localhost` or `127.0.0.1` URL is swapped for `10.0.2.2` at run time (the emulator's address for your machine); the README says how to allow plain `http` for a local server (Android `usesCleartextTraffic` in the debug manifest, iOS `NSAllowsLocalNetworking`).
  - `dart`: a Dart command line app on `orvano` (client mode): `dart run bin/main.dart sign-up <email>` and `sign-in <email>` read the password from the `ORVANO_PASSWORD` variable or one line of standard input and print the user's ID and email, never a token; `whoami` is not offered (it keeps no session). `lib/orvano_options.dart` holds the URL and project, and a unit test covers the argument parsing.
  - Each works on a new project as it is: every sign in method and sign up are on until changed (spec 0027 AC-12), a user may sign in before verifying the email (spec 0018), and no template passes `redirect_url`, so no SMTP setup is needed. A refusal (`auth.method_disabled`, `auth.sign_up_disabled`, `user.email_taken`, `request.validation_failed`) is shown with the server's detail.
- **AC-11** (SDK version): every template's SDK dependency is `^{{sdk_version}}`, the CLI's own version (one release builds the CLI and the SDKs with one version, spec 0029). A development build (a version with `-dev`) writes that version as it is; the templates' CI and the verify run swap it for the local SDK, and the README of each template says that a development build needs the same.
- **AC-12** (next steps): after a template, `init` prints the steps to run it, from the template's manifest (*Template layout*): for `next` `npm install` and `npm run dev` (then open `http://localhost:3000`); for `flutter` `flutter create --platforms=android,ios .` then `flutter run`; for `dart` `dart pub get` then `dart run bin/main.dart sign-up you@example.com`. `--json` lists them in `next_steps`. `init` runs none of them: it never starts another program.

*Agent setup*

- **AC-13** (editors): with `--agent`, the editors are the `--editor` values mapped to feature 70's `SkillAgent` (`claude` `Claude`, `codex` `Codex`, `cursor` `Cursor`, `copilot` `Copilot`, `gemini` `Gemini`), else feature 70's detection `SkillAgents.Detect(root)` (spec 0078) without `Agents`. The skills installer always gets the editors plus `Agents`, and `AGENTS.md` is always written with `--agent`; the result's `editors` lists the editors only. When there is no editor, `init` prints the notice "No editor found in this folder. Pass --editor claude, codex, cursor, copilot or gemini to write its MCP settings." and still writes `AGENTS.md` and installs the skills for `Agents`. (Assumption on spec 0078, pinned by a test: `Detect` answers `[Agents]` for a folder with no marker.)
- **AC-14** (MCP settings): for each editor, `init` writes the server entry `orvano` into the editor's project settings file (*Editors*): by default (`--mcp local`) the stdio entry that starts `orvano mcp` with no argument, so the editor's agent reaches the project this folder is linked to through the person's own CLI login (spec 0072); with `--mcp remote` the entry for `<instance>/mcp` over HTTP, where the editor signs in with OAuth on first use (spec 0063) and the person picks the project at consent. No entry ever holds a token, a key, a project ID or any header. The exact entries are in *Editors*. The stdio entry relies on the editor starting `orvano mcp` inside the project folder, so `ProjectRoot.Find` finds the link (true for the five editors when the folder is the opened workspace; the docs page says what to add otherwise). With `--mcp remote` and an instance URL whose host is a loopback or private address, `init` prints the notice "The settings name <url>, which only this machine or network reaches." 
- **AC-15** (merge): a settings file that does not exist is created holding only `init`'s entry (two space indent, `\n`, one trailing newline). An existing JSON file that parses as strict JSON (no comments, no trailing commas, no repeated member name) with an object (or nothing) at the editor's key path gets the `orvano` entry added and every other member kept in its order, written back in the file's own style: its indent (two or four spaces or a tab, from its first indented line; two when it has none), its line ending (`\r\n` when its first line break is one), its byte order mark when it had one, and one trailing newline (`updated`). An existing `orvano` entry equal to `init`'s (deep JSON equality) is `unchanged`; a different one is `skipped` (reason `exists`) unless `--force` replaces it (`replaced`). A file that is not strict JSON, or whose key path holds something other than an object, is never rewritten, even with `--force`: it is `skipped` (reason `not_plain_json`) and the entry to add by hand is printed. A settings file that is a link is `skipped` (reason `link`), with the entry printed. Codex's TOML file (*Editors*) is never parsed, so the rules are conservative: missing is created with `init`'s table; present and holding `init`'s exact table text (line ends ignored) is `unchanged`; present with any line, outside comments, that starts with `[mcp_servers.orvano` or `[mcp_servers."orvano"`, holds `mcp_servers.orvano` or `mcp_servers =`, or starts with `orvano` under a `[mcp_servers]` header, is `skipped` (reason `exists`, even with `--force`); present and holding `"""` or `'''` (a multiline string `init` will not reason about) is `skipped` (reason `not_plain_toml`); otherwise the table is appended after one empty line, with a line break first when the file does not end in one, in the file's line ending style (`updated`). Every skipped case prints the table to add by hand. _Amended 2027-01-01: table headers and keys are compared with their spaces and quotes taken off, and a header that cannot be read skips the file as `not_plain_toml`._
- **AC-16** (`AGENTS.md`): `init` renders `templates/agent/AGENTS.md.tmpl` into one block between the lines `<!-- orvano:start -->` and `<!-- orvano:end -->`. A marker counts only as a whole line (trimmed) outside a fenced code block (` ``` ` or `~~~`). No `AGENTS.md`: the file is the block (`created`). An `AGENTS.md` without those lines: the block is appended after one empty line in the file's line ending style (`updated`). One start and one end line in order: the same block (line ends ignored) is `unchanged`, another one `skipped` (reason `edited`) unless `--force` replaces only the lines between them (`replaced`). Markers missing their pair, repeated or out of order: `skipped` (reason `markers_broken`), even with `--force`. A link is `skipped` (reason `link`). The block carries no URL, project ID or secret (the link file stays the only place that names the project), only the template's stack section and the rules of *AGENTS.md block*.
- **AC-17** (Claude Code and Gemini CLI read `AGENTS.md`): for `claude`, a missing `CLAUDE.md` is created as `This project's context for AI tools lives in AGENTS.md.\n\n@AGENTS.md\n`; an existing one holding a line that is `@AGENTS.md` once trimmed is `unchanged`; another is `skipped` (reason `no_import`) with the notice "Add a line @AGENTS.md to CLAUDE.md so Claude Code reads AGENTS.md.", unless `--force` appends that line after one empty line (`updated`). For `gemini`, when `.gemini/settings.json` has no `context.fileName`, `init` sets it to `["AGENTS.md", "GEMINI.md"]` in the same merge as AC-15; a present one (a string or a list) is left alone, with the notice "Add AGENTS.md to context.fileName in .gemini/settings.json so Gemini CLI reads it." when it does not name `AGENTS.md`.
- **AC-18** (skills): with `--agent`, `init` installs the skills by calling feature 70's installer in process, `SkillInstaller.Run(new SkillInstallRequest(root, editors + Agents, SkillInstallMode.Install, force, dryRun, version))`, and reports its result under `skills` (feature 70's JSON form) and, in text, with feature 70's own lines after `init`'s file lines. `--force` reaches the installer too, so it also replaces skill files you edited (the docs say so). The installer's own path and overwrite checks are spec 0078's. An error from the installer ends `init` with that error, after the files already written. `init` holds no copy of any skill and no second installer.
- **AC-19** (`orvano` on `PATH`): when the stdio entry is written and no `orvano` is found on the `PATH` `init` sees (on Windows, `orvano` with each `PATHEXT` ending), it prints the notice "Your editor starts orvano mcp, but orvano is not on your PATH. Install the CLI (https://orvano.dev/docs/cli/quickstart/) or put the full path to orvano in the settings." On Windows, when only `orvano.cmd` (the npm shim) is found, the notice says some editors need `"command": "cmd", "args": ["/c", "orvano", "mcp"]`.

*Rules every write follows*

- **AC-20** (path safety): every target path is the root joined with a relative path that has no empty, `.` or `..` segment (template paths are checked by `SourcePaths` from `Orvano.Wire` at run time; `ProjectTemplatesTests` checks the same and also refuses Windows reserved names, a trailing dot or space, and two paths equal ignoring case). Before writing, `init` checks each existing ancestor folder between the root and the target: a link among them (on Windows any reparse point, which covers junctions) stops the run before any write with exit `6` `cli.unsafe_path` naming the path. A template target that is itself a link is a conflict (AC-9); an agent settings target that is a link is skipped (AC-15, AC-16). Each file is written to a temporary file in its folder and moved into place: a create moves without overwrite (a file that appeared meanwhile is a conflict, exit `7`), an update or replace first checks the target still has the bytes read when planning (else exit `7` `cli.file_exists`, "<path> changed while init ran") and keeps the old file's Unix mode. A replaced link is replaced, never followed. A failed write removes its temporary file and stops with exit `1` `cli.write_failed` naming the path and the reason. New folders get the default mode; no file is made executable. _Amended 2027-01-01: the temporary file of an update or replace starts with no more than the owner's read and write, and gets the kept mode once written._
- **AC-21** (order): (1) the flags (AC-1); (2) the instance, the credential and the project choice, with no create yet (AC-2 to AC-4); (3) every local plan: the link check (AC-5), the template render and conflicts (AC-9), the agent files' parse results (AC-15 to AC-17) and the path checks (AC-20), so a conflict stops the run before anything is created; (4) the create, when one is due, then at once the link file; (5) the config reads (AC-6); (6) the writes in this order: `orvano.json` and migrations, template files, `.gitignore`, `AGENTS.md`, `CLAUDE.md`, MCP settings, skills. A failure after a write leaves what was written (each file whole) and the error names the step and, after a create, the project's ID; running the same `init` again finds the link (AC-4 reuse), finishes the rest and reports the written files `unchanged`.
- **AC-22** (dry run): `--dry-run` creates no project, folder or file and calls the skills installer with `DryRun: true`. It still signs in and reads (projects, the config sections) so it can say what would be written, so it needs a CLI login like the real run (exit `3` without one). Each file is listed with the action it would get (`create`, `update`, `replace`, `unchanged`, `kept`, `skip`); `orvano.json` is listed but not printed; with a project still to create, the project is `{ "id": null, "name": <name>, "created": false }`, `orvano.json` is listed as `create` with the note "the new project's setup", `config` is `null`, and template files that hold the project ID are rendered with `prj_` and 26 `0`s (an existing one is a conflict, as AC-9 says). The last line is "Dry run: nothing was created or written." The exit code is the one the real run would give at the point it stops (a conflict is still exit `7`).
- **AC-23** (output): without `--json`, one line per file (`Created AGENTS.md`, `Kept orvano.json`, `Skipped .vscode/mcp.json: it has comments, so add this entry by hand:` then the entry), then the notices, then "Next:" and the steps. With `--json`, one document (*Result*). Paths are relative to the root with `/` separators. Errors follow spec 0031 (one JSON object on stderr).
- **AC-24** (idempotent): running the same `init` again on the same folder, with the files as `init` left them, changes nothing and exits `0`: every file is `unchanged` or `kept`, the link `unchanged`, and the skills installer reports its own unchanged result. `init` without `--template` is always safe to run again, whatever you changed since.

*Release, CI and docs*

- **AC-25** (mirror): each release run builds the mirror tree: the `templates/` folder (without `templates/AGENTS.md`, `templates/CLAUDE.md` and `templates/ci/`) plus `manifest.json` (`{"version", "templates": {<name>: {"files": [{"path", "sha256", "size"}]}}}`), a `README.md` and the MIT `LICENSE` (the CLI's), and uploads it as `templates/` in the `release-<version>` artifact. `Publish` checks before anything is published that the release App's token reads `orvanohq/templates`, and after the GitHub Release pushes that tree as one commit replacing `main`'s whole tree, then the tag `v<version>`, only when `cli_channels` is true (the same channel rule as the tap, spec 0077 AC-8). It uses the tap and bucket's App token, whose repositories gain `templates`; no other token. A rerun skips a tag that exists; a dry run and a release that does not move the channels push nothing. `RELEASING.md` step 9 describes the repo.
- **AC-26** (CI): `InitIntegrationTests` (in the `SharedTestServer` collection) runs the built CLI against `tools/Orvano.SdkTestServer` with its own CLI login `cli_token_init`: `init --new-project`, `--template next`, `dart` and `flutter` into fresh folders, `--agent --editor` for all five editors, then checks the files, that `orvano plan` shows no change, the rerun of AC-24, a conflict without `--force`, and runs the `dart` template's first call (`sign-up`) and builds the `next` template (`next build`) against the local SDKs. The `flutter` job renders the `flutter` template with `templates/ci/render.sh` and runs `flutter analyze --fatal-infos` and `flutter test` on it. `ci-changes.sh` maps `templates/*` to the jobs that read it.
- **AC-27** (docs): the docs site gains `/docs/cli/init/` (sidebar after "CLI quickstart"): what `init` does, the project choice, `orvano.json`, each template and its next steps, `--agent` with the file each editor gets (local and remote), the merge rules, `--force`, `--dry-run`, and that no token is ever written. `/docs/cli/reference/` lists `orvano init`, `cli.unsafe_path` and `cli.write_failed`; `/docs/start/local-mcp/` says `orvano init --agent` writes the settings for you; `/docs/cli/quickstart/` points to the page.

## Decision

**Chosen option**: Option 1: templates authored in `templates/`, embedded in the CLI and mirrored to the public repo by the release; `orvano.json` from the `pull` path; agent settings pointing at `orvano mcp`.

`orvano init` is a CLI only command (no server operation) that composes the link of spec 0031, the pull of spec 0075, the embedded templates, the `orvano mcp` entry of spec 0072 and the skills installer of spec 0078, and writes into the person's folder only by the merge and conflict rules above.

**Implementation skills**: `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`) · `nextjs-app-router-patterns` (`.claude/skills/nextjs-app-router-patterns/`) for the `next` template

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| `docs/design/spec.md`, AI native layer, MCP auth (1) | "a scoped agent token that `orvano init --agent` creates and writes into the editor's MCP config" | `orvano init --agent` writes the editor's settings for `orvano mcp` (spec 0072), which issues a session agent token from the CLI login in memory, or for `/mcp` with OAuth; no token is written to any file (spec 0079) |
| `docs/design/spec.md`, CLI table, `orvano init` | "install skills and MCP config" | adds: `--template` from the templates built into the CLI and mirrored to `OrvanoHQ/templates`; `orvano.json` as `orvano pull` writes it |
| `docs/scope/cli.md` row 71 | "`--template flutter\|next\|dart` starts from the public `templates` repo" | "starts from the templates built into the CLI, which each release mirrors to the public `templates` repo"; design box ticked and linked |
| Spec 0075, follow up "`orvano init` (feature 71) writes `orvano.json` with `version`, `$schema` and `database`" | A minimal document | Done another way: `init` writes what `pull` writes (AC-6), so `plan` is clean; tick it with that note |
| Spec 0072, follow up "`orvano init --agent` … may write the editor's MCP settings for `orvano mcp`" | Open | Done (AC-14); tick it |
| Spec 0031, handoff row 71 | "links through the same `.orvano/link.json` and writes `orvano.json` beside it" | Done (AC-5, AC-6) |
| Spec 0077, `Publish` | Tap, bucket and winget | Adds the templates preflight and mirror push (AC-25) with the same App token, whose repositories gain `templates` |
| `cli/AGENTS.md`, `templates/AGENTS.md` (new), root `AGENTS.md` | | `Commands/Init/`, the templates folder and its rules. For `/sync` |

### Projects and files this feature creates or changes

| Path | Change |
|---|---|
| `templates/next/`, `templates/flutter/`, `templates/dart/` | The three templates (*Template layout*), each with `template.json` |
| `templates/agent/AGENTS.md.tmpl`, `templates/agent/stack-next.md`, `stack-flutter.md`, `stack-dart.md` | The `AGENTS.md` block (*AGENTS.md block*) and each template's `### Stack` part, appended with `--template` |
| `templates/AGENTS.md`, `templates/CLAUDE.md` | Contributor context for the folder (not embedded, not mirrored) |
| `templates/ci/render.sh` | CI only: renders a template with fixed values and the SDK as a path dependency, for the `flutter` job (AC-26) |
| `cli/Orvano.Cli/Orvano.Cli.csproj` | Embeds `templates/next|flutter|dart|agent/**` under `project-templates/` (excluding `node_modules`, `.dart_tool`, `build`, `.next`) |
| `cli/Orvano.Cli/Commands/Init/InitCommand.cs` | The command, flags, order (AC-1 to AC-7, AC-12, AC-21 to AC-24) |
| `cli/Orvano.Cli/Commands/Init/ProjectTemplates.cs` | Reads the embedded templates and manifests, renders placeholders (AC-8, AC-11) |
| `cli/Orvano.Cli/Commands/Init/FilePlan.cs` | The planned writes, conflict and path checks, atomic write (AC-9, AC-20) |
| `cli/Orvano.Cli/Commands/Init/AgentFiles.cs` | MCP settings per editor, JSON and TOML merge, `AGENTS.md` block, `CLAUDE.md`, Gemini context (AC-13 to AC-17, AC-19) |
| `cli/Orvano.Cli/Commands/Init/InitSkills.cs` | The one seam to feature 70's skills pack (AC-13, AC-18): `SkillAgents.Detect` (the five editors, without `Agents`) and `SkillInstaller.Run` with the editors plus `Agents`; an installer write failure ends `init` after the report |
| `cli/Orvano.Cli/Commands/Config/PullCommand.cs` | The read and write of AC-6 moved into a shared `ConfigPull` that `pull` and `init` both call |
| `cli/Orvano.Cli/Core/CliContext.cs` | A way to set the root (`UseRoot`) before anything reads it (AC-2) |
| `cli/Orvano.Cli/Core/CliErrors.cs` | `UnsafePath` (`cli.unsafe_path`, exit `6`), `WriteFailed` (`cli.write_failed`, exit `1`) |
| `cli/Orvano.Cli/Cli.cs` | Adds `InitCommand.Create(host)` |
| `cli/Orvano.Cli.Tests/` | `InitCommandTests` (unit, `FakeApi`), `ProjectTemplatesTests` (layout, placeholders, `SourcePaths`, the embedded set equals the repo folder), `AgentFilesTests` (every merge case), `Integration/InitIntegrationTests`; the pinned command lists |
| `tools/Orvano.SdkTestServer` | A CLI login `cli_token_init` in `.sdk-test-server.json` (README, `tools/AGENTS.md`) |
| `.github/workflows/ci.yml`, `.github/scripts/ci-changes.sh` | The `Init integration tests` step in `sdk-integration` before "Config as code integration tests"; the `flutter` job's template step; `templates/*` mapped (AC-26) |
| `.github/workflows/release.yml`, `.github/scripts/release-templates.sh`, `.github/scripts/release-test.sh`, `RELEASING.md` | AC-25 |
| `website/src/content/docs/docs/cli/init.mdx` ("Start a project"), `website/samples/cli/init/mcp.json` (checked by `AgentFilesTests`), `website/astro.config.mjs`, `website/tests/docs.spec.ts`, `website/tests/helpers.ts`, `cli/reference.mdx`, `cli/quickstart.mdx`, `start/local-mcp.mdx` | AC-27 |

No server, contract or SDK change: `contract export --check` and the SdkGen `--check` stay clean, and the server's pinned lists are untouched.

### Names

- **Project name default** (interactive create): the root folder's name, cut to the server's project name length; the server's own validation decides (a refused name is shown with its detail and asked again, at most three times).
- `{{package_name}}` (npm `name`): the root folder's name lowercased, every run of characters outside `[a-z0-9._-]` made one `-`, leading `.`, `_` and `-` removed, cut to 214 characters; empty gives `orvano-app`.
- `{{dart_package}}` (pubspec `name`): lowercased, every run outside `[a-z0-9_]` made one `_`, trimmed of `_`, prefixed `app_` when it starts with a digit or is a Dart reserved word or built in identifier (the full keyword table of the Dart language specification), empty gives `orvano_app`.

### Template layout

```
templates/<name>/
  template.json          # {"description", "next_steps": ["..."], "sdk": "orvano" | "orvano_flutter"}
  README.md.tmpl
  dot_gitignore          # written as .gitignore
  ...app files, some ending .tmpl
```

`template.json` is read by `init` (next steps, AC-12) and never written. Allowed in a template: regular files only, paths that pass `SourcePaths`, no `orvano.json`, `.orvano/`, `orvano/`, `AGENTS.md`, `CLAUDE.md`, `.mcp.json`, `.cursor/`, `.vscode/`, `.codex/` or `.gemini/` (those belong to AC-6 and `--agent`), no lockfile, at most 64 files and 512 KiB per template. `ProjectTemplatesTests` checks all of it and that the embedded resources equal the repo files.

### Placeholders

`{{orvano_url}}` (the instance URL in use), `{{project_id}}`, `{{project_name}}`, `{{package_name}}`, `{{dart_package}}`, `{{sdk_version}}` (the CLI's version), `{{template}}`. Only in `.tmpl` files; any other `{{…}}` in a `.tmpl` file fails `ProjectTemplatesTests`. Rendering is one pass from left to right, so a value that holds `{{` is never expanded again. In `.md` targets the project name is written with every Markdown special character (`\`, `` ` ``, `*`, `_`, `[`, `]`, `<`, `>`, `#`, `|`) escaped by a backslash. A value is inserted as it is, except in `.dart`, `.ts`, `.tsx`, `.json` and `.yaml` targets, where `init` checks that the value holds no `"`, `'`, `\`, `$`, newline or control character (true for every source above: a normalized URL, a `prj_` ID and the two package names); a project name with any of them is written only to `README.md` and `AGENTS.md`, which are Markdown. Dry run fills `{{project_id}}` with `prj_` and 26 `0`s when the project does not exist yet.

### Templates

| Template | Files (besides `README.md`, `.gitignore`, `template.json`) | First call | Values |
|---|---|---|---|
| `next` | `package.json.tmpl` (scripts `dev`, `build`, `start`; `next`, `react`, `react-dom` at the versions `examples/next` pins; `orvano` `^{{sdk_version}}`), `tsconfig.json`, `next.config.ts`, `proxy.ts` (`orvanoProxy`), `app/layout.tsx`, `app/page.tsx`, `app/sign-in/page.tsx`, `app/sign-in/actions.ts` (sign up, sign in and sign out), `app/sign-in/form.tsx`, `dot_env.local.tmpl` | `auth.signUpWithPassword` in a Server Action | `.env.local`: `NEXT_PUBLIC_ORVANO_URL={{orvano_url}}`, `NEXT_PUBLIC_ORVANO_PROJECT={{project_id}}` |
| `flutter` | `pubspec.yaml.tmpl` (`orvano_flutter: ^{{sdk_version}}`, `flutter_lints`), `analysis_options.yaml`, `lib/main.dart`, `lib/orvano_options.dart.tmpl`, `lib/sign_in_screen.dart`, `lib/home_screen.dart`, `test/widget_test.dart` | `auth.signUpWithPassword` from the sign in screen | `lib/orvano_options.dart`: `orvanoUrl`, `orvanoProject` constants; `allowInsecureHttp` only when the URL is `http://` |
| `dart` | `pubspec.yaml.tmpl` (`orvano: ^{{sdk_version}}`, `lints`, `test`), `analysis_options.yaml`, `bin/main.dart`, `lib/app.dart` (argument parsing and the calls), `lib/orvano_options.dart.tmpl`, `test/app_test.dart` | `auth.signUpWithPassword` | `lib/orvano_options.dart`, overridable by `ORVANO_URL` and `ORVANO_PROJECT` |

The project ID and URL are not secrets; they are what a client app ships. No template holds an API key or any secret, and none needs one.

### Editors

| `--editor` | Settings file | Key path | Local entry | Remote entry |
|---|---|---|---|---|
| `claude` | `.mcp.json` | `mcpServers.orvano` | `{"command": "orvano", "args": ["mcp"]}` | `{"type": "http", "url": "<instance>/mcp"}` |
| `cursor` | `.cursor/mcp.json` | `mcpServers.orvano` | `{"command": "orvano", "args": ["mcp"]}` | `{"url": "<instance>/mcp"}` |
| `copilot` | `.vscode/mcp.json` | `servers.orvano` | `{"type": "stdio", "command": "orvano", "args": ["mcp"]}` | `{"type": "http", "url": "<instance>/mcp"}` |
| `codex` | `.codex/config.toml` | `[mcp_servers.orvano]` | `command = "orvano"` and `args = ["mcp"]` | `url = "<instance>/mcp"` |
| `gemini` | `.gemini/settings.json` | `mcpServers.orvano` | `{"command": "orvano", "args": ["mcp"]}` | `{"httpUrl": "<instance>/mcp"}` |

`<instance>` is the normalized instance URL (spec 0031). The JSON entries are written with their members in the order shown. The Codex tables are exactly these lines (local, then remote):

```toml
[mcp_servers.orvano]
command = "orvano"
args = ["mcp"]
```

```toml
[mcp_servers.orvano]
url = "<instance>/mcp"
```
 These files are project files meant to be committed: they name a program or the public `/mcp` address and nothing secret. Each editor asks the person to trust a project's servers before it starts them (Codex and Gemini CLI read project settings only in trusted folders); the docs page says so. Windsurf, Zed and Claude Desktop keep only user wide settings, which `init` never touches; the docs page keeps their manual setup.

### AGENTS.md block

The block is the rendered `templates/agent/AGENTS.md.tmpl`: a `## Orvano` heading; what Orvano is in one line; where the project's setup lives (`orvano.json`, `orvano/migrations/`, `.orvano/link.json`, which names the linked project and stays out of Git); the loop to change the backend (`orvano plan`, `orvano apply`, `orvano db migrate new`, `orvano types --lang ts|dart`); the MCP server (`orvano` in the editor's settings, destructive changes wait for a person's approval); the rules (no API key or server code in client code, regenerate types after a schema change, set table rules before shipping, never paste a token into a file or chat); where the skills are (feature 70's folders) and the docs (`https://orvano.dev/llms.txt`); and, with `--template`, a `### Stack` part for that template (its folders, run command and SDK entry points). Without `--template` the stack part is left out.

### Errors

| Code | Exit | When | Hint |
|---|---|---|---|
| `cli.usage` | `2` | AC-1 | names the flag |
| `cli.input_required` | `2` | AC-4, no project and no prompt | "Pass --project <name or id>, or --new-project <name>." |
| `cli.file_exists` | `7` | AC-5, AC-9, AC-20 | as those criteria give it |
| `cli.unsafe_path` (new) | `6` | AC-20 | "init writes only inside the folder, never through a link. Remove the link or pick another folder." |
| `cli.write_failed` (new) | `1` | AC-20, a write the file system refused (a file open elsewhere, no permission, a full disk) | "Check that you can write <path>, then run the same orvano init again." |
| `cli.agent_token_not_allowed` | `4` | AC-4, `--new-project` | "Sign in as a person to create a project." |
| `cli.not_signed_in`, `cli.project_not_found`, `cli.project_ambiguous`, `cli.project_mismatch`, `project.name_taken` and the rest | as spec 0031 and the server give them | | |

### API surface

No new endpoint. `init` calls `project.list` (AC-4), `project.create` (AC-4), `agent_token.get_current` (an agent token, AC-4) and the reads of `ProjectState.ReadAsync` and `db pull` (AC-6), each with its own role and scope checks.

| Command | Inputs | Output | Exit |
|---|---|---|---|
| `orvano init` | AC-1 flags; the folder; the embedded templates; the existing files | the files of AC-5 to AC-18; the lines or document of AC-23 | `0`, or the codes of *Errors* |

### Result

```json
{
  "dry_run": false,
  "url": "https://orvano.example.com",
  "root": "/home/you/myapp",
  "project": { "id": "prj_…", "name": "myapp", "created": true },
  "template": "next",
  "editors": ["claude"],
  "files": [
    { "path": ".orvano/link.json", "action": "created" },
    { "path": "orvano.json", "action": "created" },
    { "path": "app/page.tsx", "action": "created" },
    { "path": "AGENTS.md", "action": "updated" },
    { "path": ".mcp.json", "action": "skipped", "reason": "exists" }
  ],
  "config": { "skipped": [], "env": [], "migrations": { "written": [] } },
  "skills": { "...": "feature 70's result document" },
  "notices": ["..."],
  "next_steps": ["npm install", "npm run dev"]
}
```

`action` is `created`, `updated`, `replaced`, `unchanged`, `kept` or `skipped` (in a dry run: `create`, `update`, `replace`, `unchanged`, `kept`, `skip`); `reason` only with `skipped`/`skip`. `template`, `editors` and `skills` are `null` when not asked for. `config` is `pull`'s result fields for `orvano.json`, or `null` when it was kept.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| root | folder | `<folder>` argument, else `CliHost.WorkingDirectory` |
| link | URL | `ResolveInstance` with the root's link file (spec 0031) |
| link | project ID and name | AC-4: `--new-project` (create answer), `--project`/`ORVANO_PROJECT` (`project.list`), the root's link file, the picker, or the agent token's project |
| create | name | `--new-project`, or the prompt (default: *Names*) |
| `orvano.json` | document | `ConfigExport.Build` over `ProjectState.ReadAsync` answers (spec 0075) |
| migrations | files | `DbPullCommand.PullAsync` (spec 0075) |
| template | files | embedded `project-templates/<name>/` |
| template | placeholders | *Placeholders*: instance URL, project, *Names*, `CliHost.Version` |
| next steps | lines | `template.json` `next_steps` |
| editors | list | `--editor`, else `SkillAgents.Detect(root)` (spec 0078) |
| MCP entry | URL | `<instance>/mcp` from the normalized instance URL |
| `AGENTS.md` | block | `templates/agent/AGENTS.md.tmpl` with `{{template}}` and the template's stack part |
| skills | files and result | `SkillInstaller.Run` (spec 0078) |
| notice | `orvano` on `PATH` | the `PATH` variable through `CliHost.Env` and the file system |
| mirror | tree and manifest | `templates/` at the tag, `release-templates.sh` |

### Key invariants

- No file a person wrote changes without `--force`, and even `--force` never rewrites a file `init` cannot parse (JSON with comments, a TOML table it did not write, broken markers).
- `init` writes only inside the root, never through a link, each file whole.
- `orvano.json` has one writer path (`ConfigExport`); after `init` writes it, `orvano plan` shows no change.
- No token, key or secret reaches any file `init` writes, its output or an error.
- `init` starts no other program and fetches nothing but the Orvano instance's API.
- The templates in the binary are exactly `templates/` at the CLI's commit, and the public mirror at `v<version>` is exactly the CLI `v<version>`'s templates.

### Security model

`init` acts with the person's own credential and its role: listing projects needs viewer, creating one developer, and reading the config sections whatever each read needs (a section it cannot read is skipped, as `pull` does). An agent token can link and write files for its own project but cannot create a project. The files it writes into the folder are inert settings and source code; the MCP entries start `orvano mcp`, whose session token lives only in memory (spec 0072), or point the editor at `/mcp`, where the person approves the agent at OAuth consent (spec 0063). A cloned repository's committed `.mcp.json` names only `orvano mcp`, which serves the project of the person's own link file, and the editor asks before it starts a project server. Template content is compiled into the binary from this repo, so `init` unpacks no download; the path checks of AC-20 still guard against a folder that holds links. This feature runs at the Beta tier: it writes into people's folders and their agents' settings.

### Configuration required

- The public repo `orvanohq/templates` with the release App installed on it (contents write), both in place; no new variable or secret (`RELEASING.md`, steps 9 and 10). No new server or CLI setting.

### Observability

`init` prints every file and its action, the notices and the next steps; with `--json` the same as one document. The created project writes `project.created` and its audit row as any create does. Nothing new on the server.

### Critical test scenarios

- Happy path: a fresh folder, `init --new-project <n> --template next --agent --editor claude --no-input --json`: project created, link, `orvano.json` equal to `pull`'s output, the template files, `AGENTS.md`, `CLAUDE.md`, `.mcp.json` with the stdio entry, the skills installer called; `orvano plan` shows no change; verifies **AC-1** to **AC-8**, **AC-10**, **AC-12** to **AC-18**, **AC-23**
- Rerun: the same command again is all `unchanged`/`kept`, exit `0`; verifies **AC-24**, **AC-5**
- Conflict: a folder with a different `package.json`: exit `7` `cli.file_exists`, no project created, nothing written; with `--force` replaced; a conflicting folder still refused; verifies **AC-9**, **AC-21**
- Merge: every case of AC-15 to AC-17 (missing, plain JSON with other servers, equal entry, different entry with and without `--force`, JSONC file, wrong type, TOML with and without the table, `AGENTS.md` with no markers, equal, edited and broken markers, `CLAUDE.md` with and without the import, Gemini context present and absent); verifies **AC-15** to **AC-17**
- Path safety: a link in the root pointing outside (`app` -> `/tmp/x`): exit `6` before any write; a template target that is a link is a conflict and with `--force` is replaced, not followed; `.mcp.json` as a link is skipped; a file changed between plan and write is exit `7`; a replaced file keeps its mode; verifies **AC-20**
- Rerun and relink: a rerun after a failure past the create reuses the linked project of that name; a link to another project is exit `7` without `--force`; a linked project that is gone is exit `5`; an existing `.gitignore` gets the missing lines; verifies **AC-4**, **AC-5**, **AC-9a**, **AC-21**
- Style keeping: a CRLF, four space, BOM `.vscode/mcp.json` keeps its style after the merge; a JSON file with a repeated member is `not_plain_json`; verifies **AC-15**
- Dry run: no project, folder or file; listed actions; JSON `dry_run: true`; a conflict still exits `7`; verifies **AC-22**
- Agent token: links its own project; `--new-project` exit `4`; another `--project` `cli.project_mismatch`; verifies **AC-4**
- Not signed in: exit `3`; no input and no project: `cli.input_required`; verifies **AC-3**, **AC-4**
- Templates: layout and placeholder rules, embedded set equals the repo, no file holds a token prefix (`orl_`, `ora_`, `orf_`, `ork_`) or a `.env` file the template's `.gitignore` does not ignore; `dart` first call signs up against the SDK test server; `next build` passes on the local SDK; `flutter analyze` and `flutter test` pass; verifies **AC-8**, **AC-10**, **AC-11**, **AC-26**
- Mirror: `release-templates.sh` builds the tree, manifest and LICENSE, refuses an out dir inside the checkout; against a fake `gh` the preflight, the push (one tree with exactly the mirror, one commit, `main` moved without force, the tag) and the rerun that skips; one App token in the workflow; verifies **AC-25**

## Build plan

1. **The thread**: `InitCommand` with the root (AC-2), credential and project pick, create and link (AC-3 to AC-5), `orvano.json` through a `ConfigPull` shared with `pull` (AC-6, AC-7), the file plan with conflicts, path checks and atomic writes (AC-9, AC-20, AC-21), the result and dry run (AC-22, AC-23), and unit tests over `FakeApi`; satisfies **AC-1** to **AC-7**, **AC-9**, **AC-20** to **AC-24**
2. **Templates**: `templates/next|flutter|dart`, the embedding, `ProjectTemplates` with placeholders and next steps, `ProjectTemplatesTests`; satisfies **AC-8**, **AC-10** to **AC-12**
3. **Agent setup**: `AgentFiles` (the five editors, local and remote, JSON and TOML merge, `AGENTS.md` block, `CLAUDE.md`, Gemini context, the `PATH` notice), the call into feature 70's installer; satisfies **AC-13** to **AC-19**
4. **Integration and CI**: `cli_token_init` on the SDK test server, `InitIntegrationTests` (with the template builds and the `dart` first call), `templates/ci/render.sh` and the `flutter` job step, `ci-changes.sh`; satisfies **AC-26**
5. **Mirror**: `release-templates.sh`, the release workflow steps, `release-test.sh`, `RELEASING.md`; satisfies **AC-25**
6. **Docs and close**: the `/docs/cli/init/` page and the other pages, the amendments of *Where this spec changes earlier documents*; satisfies **AC-27**

## Consequences

**Positive**:
- One command takes a person or an agent from an empty folder to a linked project, a running app and a configured editor.
- `init` works with no network beyond the instance, and a template always matches the CLI and SDK version.
- No token at rest: the editor's agent signs in through `orvano mcp` or OAuth.

**Negative / tradeoffs**:
- New template content ships only with a CLI release; a template fix waits for one.
- The binary grows by the templates (well under 1 MiB together).
- A development CLI's templates name a `-dev` SDK version that no registry has, so trying a template from source needs the local SDK swap the README explains.
- Settings files with comments and user wide editor settings (Windsurf, Zed, Claude Desktop) are left for the person to edit.

**Neutral**:
- The Flutter template asks the person to run `flutter create` for the platform folders, which keeps the template small and the bundle ID theirs.

## Follow-up

- [ ] `--template <git URL or path>`: fetch a third party template from a pinned commit with a checksum, a safe unpack (`SourcePaths`, size caps) and a trust prompt; the mirror's `manifest.json` is the format to reuse.
- [ ] User wide editor settings (Windsurf, Zed, Claude Desktop) behind an explicit `--global` flag.
- [ ] A browser test that runs the `next` template's sign in against the SDK test server in CI (verify does it by hand).
- [x] Wire `InitSkills` to feature 70's installer once spec 0078 merges (done with spec 0078's pull request): `Detect` becomes `SkillAgents.Detect` (without `Agents`) and `Install` calls `SkillInstaller.Run` with the editors plus `Agents` (AC-13, AC-18). Until then `init --agent` writes `AGENTS.md` and the MCP settings and prints that skills are not installed yet.
