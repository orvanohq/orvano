# 0078. Skills pack: eleven Agent Skills authored in `skills/`, installed by `orvano skills install|update`, served by `get_skill`

**Date**: 2026-12-14
**Status**: Accepted

> Amended 2027-01-01: AC-12: the temporary file has a random name and is always a new file.

## Summary

A coding agent builds better on Orvano when it carries short, exact instructions for each job: which SDK calls to make, what goes wrong, and what to check before it stops. This spec adds those instructions as eleven Agent Skills (folders with a `SKILL.md` file, the open format most coding agents now read). They are written once in this repo under `skills/`, built into the CLI and the server from that one folder, and copied to the public `orvanohq/skills` repo at each release. `orvano skills install` writes them where each agent looks (Claude Code, Codex, Cursor, Copilot, Gemini, Windsurf, or a shared `.agents/skills/` folder), `orvano skills update` refreshes copies the person has not edited, and the MCP tool `get_skill` answers the same text to an agent that only has the MCP server.

## Requirements

**User stories**:
- As a developer, I want one command that puts Orvano's skills where my coding agent reads them, so that the agent writes correct Orvano code without me pasting docs.
- As a developer who edited a skill, I want `orvano skills update` to leave my edited copy alone and tell me so, so that an upgrade never silently throws my changes away.
- As a coding agent with only the MCP server, I want `get_skill` to answer the same skill text the CLI installs, matching the server's version, so that I follow current SDK calls.
- As a maintainer, I want every SDK call a skill shows to compile in CI, so that a skill never teaches a stale signature.
- As feature 71 (`orvano init --agent`), I want the install logic in one reusable place, so that `init` installs skills exactly like `orvano skills install`.

**Acceptance criteria** (the contract, each one checkable on its own):

*The pack*

- **AC-1**: `skills/` at the repo root holds exactly the eleven skill folders the design spec names: `orvano-quickstart`, `orvano-auth-flutter`, `orvano-auth-nextjs`, `orvano-schema-design`, `orvano-permissions`, `orvano-storage-uploads`, `orvano-realtime`, `orvano-functions`, `orvano-deploy-site`, `orvano-email`, `orvano-debugging`; each folder holds exactly one file, `SKILL.md`. The folder also holds `README.md` (what the pack is, how to install it, that it is generated from `orvanohq/orvano` and takes no pull requests) and `LICENSE` (MIT, the CLI's text). `SkillPackTests` pins the eleven names.
- **AC-2**: Every `SKILL.md` opens with YAML front matter (the first line `---`, closed by the next `---` line) holding exactly these keys, in this order, each on one line: `name` (equal to the folder name, matching `^orvano-[a-z0-9]+(-[a-z0-9]+)*$`, at most 64 characters), `description` (1 to 1,024 characters, one line, plain text, saying what the skill does and when an agent should use it, starting with "Use when"), `license: MIT` and `compatibility` (1 to 500 characters, the fixed text in *Skill format*). No `metadata` key: the installer adds it (AC-12).
- **AC-3**: Every `SKILL.md` body has these level two headings in this order, other `##` headings allowed between them: `## When to use`, `## SDK calls`, `## Common mistakes`, `## Before you finish`. From `## Before you finish` to the next `##` heading or the end of the file there are only blank lines and `- [ ] ` items, at least three. A skill is at most 500 lines and 32 KiB, uses `\n` line endings, and ends with one newline.
- **AC-4**: Program code in a `SKILL.md` appears only in a fenced block whose language is `ts`, `tsx`, `dart` or `csharp`, and only directly after a marker line `<!-- sample: <path> -->`, where `<path>` names a file under `website/samples/` whose extension gives the fence language: `.ts` `ts`, `.tsx` `tsx`, `.dart` `dart`, `.cs` `csharp` (any other extension, a file under `cli/`, a generated types file `check-samples.mjs` lets go unshown, and `csharp/Program.cs` are refused). The block's text equals that file's text exactly (line endings normalized, the file's final newline dropped). Other fences use only the docs inline list (`bash`, `sh`, `json`, `jsonc`, `yaml`, `toml`, `dotenv`, `http`, `text`, `diff`, `xml`) and carry no marker. A fence without a language, a program fence without a marker, a marker not followed by a fence, a missing file or a changed text fails `SkillPackTests`, which names the skill, the line and the fix ("Copy website/samples/<path> into the block").
- **AC-5**: No inline code span in a `SKILL.md` contains `(`, so a call with arguments is only ever shown from a compiled sample. An inline span shaped like a member chain (`^[a-z][A-Za-z0-9]*(\.[a-z][A-Za-z0-9]*)+$`) whose first segment appears as a whole word in a sample the same skill shows (AC-4) must itself appear verbatim in one of those samples; a span whose last segment is a file extension (`json`, `yaml`, `toml`, `md`, `ts`, `tsx`, `dart`, `cs`, `html` and the like) names a file, not a member, and other spans (`orvano.json`, `app.example.com`) are not checked. `SkillPackTests` checks both.
- **AC-6**: Every line in a `bash` or `sh` fence of a `SKILL.md` that starts with `orvano ` (after a leading `$ ` is dropped; `#` lines skipped) names a command path the CLI has, checked by `SkillCommandTests` in the CLI tests over the skills embedded in the binary: the line is cut at the first `|`, `&&`, `;` or ` \`, a `<...>` placeholder becomes `x`, it is split on spaces with double quotes kept together, and System.CommandLine's parse (never an invoke) reports no unrecognized command or option.
- **AC-7**: `website/scripts/check-samples.mjs` counts a sample named by a skill's marker as shown, and reports a marker that names no file; its `node --test` suite covers both. A sample only a skill shows is therefore not an orphan.

*One source, built in*

- **AC-8**: `Orvano.Wire` gains `Orvano.Wire.Skills`: `SkillPack.FromAssembly(Assembly)` reads every embedded resource whose logical name is `skills/<name>/SKILL.md`, parses its front matter (AC-2), and answers the skills in ordinal name order with `Name`, `Description`, `Markdown` (the whole file as written in the repo). `Find(name)` answers one or null. It is pure (no file system, no network) and AOT safe.
- **AC-9**: `cli/Orvano.Cli/Orvano.Cli.csproj` and `server/src/Modules/Orvano.Modules.Ai/Orvano.Modules.Ai.csproj` each embed `skills/**/SKILL.md` with the logical name `skills/%(RecursiveDir)SKILL.md` (path separators normalized to `/` by the reader). A CLI test and a server unit test each read their assembly's pack and require it to equal the files under `skills/`, name for name and byte for byte; `deploy/orvano.Dockerfile` copies `skills/` before the build so the image carries the same pack.

*Install and update*

- **AC-10**: `orvano skills install [--agent <id>]... [--dir <path>] [--force]` with the global `--dry-run`, `--json` and `--no-input` writes the pack for the chosen agents. Agents: every `--agent` given (values in *Destinations*; another value is `cli.usage`, exit `2`), else every agent whose marker exists in the root folder, else `agents`. The root folder (`update` uses the same): `--dir` (relative to the working folder; a missing folder is `cli.input_invalid`, exit `6`), else the first folder from the working folder upwards that `ProjectRoot.Find` recognises (`.orvano/`, `orvano/` or `orvano.json`), else the first one holding `.git`, else the working folder. It needs no sign in, no link and no network.
- **AC-11**: The target folders are the chosen agents' folders (*Destinations*), each once: `codex` and `agents` share `.agents/skills/`, two folders that resolve to the same directory (a symlink) count once, `copilot` adds `.github/skills/` only when neither `.claude/skills/` nor `.agents/skills/` is already a target, and `gemini` adds `.gemini/skills/` only when `.agents/skills/` is not. Otherwise a skill may land in two folders (a repo with both `CLAUDE.md` and `AGENTS.md` gets `.claude/skills/` and `.agents/skills/`); that is accepted, since the agents that read both use one copy per name. The `agents` agent also writes the `AGENTS.md` block (AC-14).
- **AC-12**: Each skill is written to `<folder>/<name>/SKILL.md` as the pack's text with a stamp: two lines added at the end of its front matter, `metadata:` then `  orvano-version: "<v>"` and `  orvano-digest: "sha256:<hex>"` (a two space indent), where `<v>` is the CLI's version (`CliHost.Version` with any `+<build>` suffix dropped; a dev build stamps `0.3.0-dev`) and `<hex>` the lowercase SHA-256 of the UTF-8 file text with the `orvano-digest` line removed (*Stamp*). A write resolves a symlinked file to its final target, writes a new file with a random name beside that target (`.<file name>.<random>.tmp`, opened only when no file or link has that name), and renames it over the target (`File.Move` with overwrite), deleting the temporary file on failure; it writes `\n` line endings and no byte order mark.
- **AC-13**: Per file, the outcome follows *Sync rules*, comparing texts after a byte order mark is dropped and `\r\n` turned into `\n`: a missing file is `installed`; a stamped file whose digest still matches its text (not edited) is `unchanged` when its text equals what would be written (it is not rewritten, so its line endings stay), else `updated`; a file with no valid stamp whose text equals the pack's skill (a copy from the public repo) is `updated`; a stamped file whose digest does not match (edited), or any other file with no valid stamp, is `kept` with the reason `edited` or `not_from_orvano`, and with `--force` is `replaced`. The digest alone decides, never the version, so an older CLI updates an unedited newer copy to its own text. A stamped `orvano-*` skill in a target folder whose name the pack no longer holds is `removed` when not edited (its `SKILL.md` deleted, then its folder only when that folder is a real, now empty directory), else `kept` (`edited`), and with `--force` `removed`. A path that exists as a folder where a file is expected, or a write or delete that fails, is an outcome `failed`; it is found in a dry run too. When any file failed, the command prints the whole result first, then the `cli.write_failed` error naming each failed path, and exits `1`.
- **AC-14**: The `AGENTS.md` block, written for the `agents` agent in `<root>/AGENTS.md`: a start line `<!-- orvano-skills:start version="<v>" digest="sha256:<hex>" -->`, the body (*AGENTS.md block*), and an end line `<!-- orvano-skills:end -->`, the digest over the body. A missing `AGENTS.md` is created holding only the block; one without the block gets it appended after one blank line; one with the block follows the same *Sync rules* as a skill, over the block only ("same text" compares the start line too, so a new version alone is `updated`), and never changes a byte outside it. A symlinked `AGENTS.md` (often a link to `CLAUDE.md`) is written through, as AC-12 says. Two start lines, a start with no end, or an end before the start count as `kept` (`edited`); `--force` then replaces from the first start line to the last end line (or the file's end).
- **AC-15**: `orvano skills update [--agent <id>]... [--dir <path>] [--force]` finds installs instead of detecting agents: every folder of *Destinations* under the root that holds at least one `orvano-*/SKILL.md` with a valid stamp, plus the `AGENTS.md` block when present (synced even when `.agents/skills/` holds no stamp, and never creating that folder), narrowed to the `--agent` folders when given. It then syncs each found folder exactly as `install` does (AC-12 to AC-14), so it also adds a skill the pack gained. With nothing found it changes nothing and says "No Orvano skills are installed in <root>. Run orvano skills install." (exit `0`).
- **AC-16**: Output. Text: one line per file that is not `unchanged` (`Installed .claude/skills/orvano-realtime/SKILL.md`, `Kept .cursor/skills/orvano-email/SKILL.md: you edited it. Run with --force to replace it.`, the `not_from_orvano` line "Orvano did not write it."), then one summary line per distinct folder naming every chosen agent that maps to it, in table order (`Codex, Agents (AGENTS.md): 11 skills in .agents/skills/ (orvano 0.3.0).`). `--json`: one document `{ "root", "version", "agents": [ids in table order], "files": [ { "path", "skill", "action", "reason" } ] }`, `path` relative to the root with `/`, `skill` null for the `AGENTS.md` block, `action` one of `installed`, `updated`, `unchanged`, `kept`, `replaced`, `removed`, `failed`, `reason` null unless `kept` or `failed`. `--dry-run` writes, deletes and creates nothing and prefixes the text lines with "Dry run: would". `kept` files never change the exit code.
- **AC-17**: The install logic is one reusable entry point in `cli/Orvano.Cli/Commands/Skills/`: `SkillAgents.Detect(root)`, `SkillInstaller.Run(SkillInstallRequest)` answering a `SkillInstallResult`, and `SkillOutput.Write(CliContext, SkillInstallResult)`; the two commands only parse flags and call them. It does no network call, prints nothing itself and never prompts, so feature 71's `orvano init --agent` calls it unchanged.

*Serving*

- **AC-18**: `GET /v1/skills` (`skill.list`, management surface, `.RequiresProject()`, `.RequiresRole(ApiRole.Viewer)`, `.AllowsAgents()`) answers `SkillList`: `version` (the server's product version) and `data`, every skill in name order as `SkillSummary` (`name`, `description`, `uri` = `orvano://skills/<name>`). It writes nothing.
- **AC-19**: `GET /v1/skills/{name}` (`skill.get`, the same marks) answers `Skill`: the summary fields, `version` and `markdown` (the pack's `SKILL.md` text exactly, with no stamp). `name` must match the name grammar and be at most 64 characters, declared on the path parameter so the contract carries `pattern` and `maxLength` (`400` `request.validation_failed`); a valid name the pack lacks answers `404` `skills.skill_not_found`, hint "Call skill.list (GET /v1/skills) for the skill names." It carries `.McpTool("get_skill", "Read an Orvano skill", <description>)`, not destructive, whose description (*Tool text*) names all eleven skills; a unit test fails when the description and the pack's names differ, when the description passes `McpTools`' description limit, or when the title passes its title limit.
- **AC-20**: Through `/mcp`, `get_skill` runs through the in process `/v1` pipeline like every tool (spec 0035): any agent token of the project may call it, a key, a CLI login or no credential gets the `/mcp` gate's `401`, and the answer equals `skill.get`'s body. `orvano mcp` serves it unchanged (spec 0072), since its session token is an ordinary agent token.
- **AC-21**: MCP resources: `resources/list` adds one entry per skill (`uri` `orvano://skills/<name>`, `name` the skill name, `title` "Orvano skill <name>", `description` the skill's description, `mimeType` `text/markdown`) after the docs entries, and `resources/templates/list` adds `orvano://skills/{name}` ("Orvano skill", "One Orvano skill as Markdown: when to use it, the SDK calls, common mistakes and a checklist. The names are in get_skill's description."). `resources/read` of such a URI parses it as spec 0069 parses docs URIs (length, fragment dropped, no query, the exact lowercase prefix `orvano://skills/`, one percent decode), makes one in process `GET /v1/skills/<name>`, and answers `text/markdown` with `markdown`; a name that fails the grammar or that the pack lacks answers JSON-RPC `-32002` "No skill <name>. Call get_skill's description or resources/list for the names." (the name shown only when it matches the grammar). Listing skills needs no scope; they are listed for every agent token.
- **AC-22**: The server instructions (still at most 1,000 characters, the length pinned by a test) end with "Read orvano://project/config and orvano://schema for context, read the skill for the job with get_skill (start with orvano-quickstart), and call search_docs for how to questions." in place of today's last sentence, and the `scaffold_app` prompt text gains, as its first step, "Read the skill orvano-quickstart with get_skill, and the skill for each part you build." (golden test updated).
- **AC-23**: `cli/commands.yaml` gains the group `skill` (`command: skills`, "Orvano skills: read them from the server, or install them for your coding agent.") and the operations `skill.list` and `skill.get` as generated, so `orvano skills list` and `orvano skills get <name>` are generated under the hand written `skills` command beside its `install` and `update`.

*Docs and mirror*

- **AC-24**: The docs site gains `/docs/start/skills/` (sidebar after "Local MCP"): what the skills are and the eleven with one line each, `orvano skills install` with the agent table (*Destinations*) and the `--agent`, `--dir`, `--force` and `--dry-run` flags, how update treats edited copies, how a skill pins to a version, `get_skill` and `orvano://skills/{name}`, and the public repo. Its sample `samples/typescript/mcp-get-skill.ts` reads a skill with the official MCP TypeScript client and compiles in `samples:check`. `/docs/cli/reference/` lists `cli.write_failed`; `contract/errors.yaml` lists `skills.skill_not_found`.
- **AC-25**: `.github/scripts/release-skills.sh` has `pack <version> <out>` (copies `skills/` to `<out>/skills`, checks AC-1's file list) and `push <version> <dir>` (clones `orvanohq/skills` with the release App token; when the tag `v<version>` exists and its tree equals `<dir>/skills` it skips with a line, so a rerun is safe, and when it exists with another tree it fails; otherwise it commits the tree of `<dir>/skills` (apart from `.git`) as "Orvano <version>" with `Signed-off-by` on top of the default branch, tags it `v<version>`, and pushes the tag, and pushes the default branch only when no existing `v*` tag is a higher version, as the CLI channels never move down). `release.yml` runs `pack` in every run (the dry run artifact gets `skills/`), and in `Publish` adds `skills` to the App token's `repositories` (`homebrew-tap,scoop-bucket,skills`), checks in the preflight that the App can reach `orvanohq/skills`, and runs `push` after the Scoop step, which runs after the images are promoted. `release-test.sh` covers `pack`, `push` against a local bare repository, and the rerun skip. `RELEASING.md` gains the one time setup step for the `skills` repo and the App's access to it.
- **AC-26**: Nothing is published from a pull request or a manual run: in a dry run `push` is never called, and the workflow reads no secret it did not read before.

## Decision

**Chosen option**: Option 1: skills authored in `skills/`, embedded in the CLI and the Ai module from that folder through one reader in `Orvano.Wire`, installed by a stamp and digest sync, served by `skill.get` as the `get_skill` tool and as `orvano://skills/{name}`, and mirrored to `orvanohq/skills` by the release workflow.

**Implementation skills**: `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`) for the CLI's embedded pack reader and commands.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, "Orvano skills" | Destinations: native `SKILL.md` folders per agent (*Destinations*) and the `AGENTS.md` block replace `.cursor/rules/` and `.github/copilot-instructions.md`, since Cursor and Copilot now read Agent Skills. Skills are authored in `orvanohq/orvano` under `skills/` and mirrored to `orvanohq/skills`, which takes no pull requests. |
| `docs/design/spec.md`, "MCP server" | The resources line gains `orvano://skills/{name}`. |
| Spec 0069 | `McpResources` gains the skill kind, entries and template; the server instructions and `scaffold_app` change as AC-22 says. |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `skills/` | `README.md`, `LICENSE`, the eleven `orvano-*/SKILL.md` |
| `server/src/Orvano.Wire/Skills/` | `SkillPack` (reader, front matter parse), `Skill`, `SkillNames` (grammar, max length) |
| `server/src/Orvano.Wire/Mcp/McpResources.cs` | `McpResourceKind.Skill`, `SkillsPrefix`, `SkillsTemplate`, the template text, the URI parse |
| `server/src/Modules/Orvano.Modules.Ai/Skills/` | `SkillCatalog` (the singleton over `SkillPack.FromAssembly`), `SkillEndpoints` (`skill.list`, `skill.get`), the wire records |
| `server/src/Modules/Orvano.Modules.Ai/AiModule.cs`, `AiErrors.cs`, `.csproj` | Mapping under `/v1/skills`, `skills.skill_not_found`, the embed |
| `server/src/Modules/Orvano.Modules.Ai/Mcp/McpResourceReader.cs`, `McpServerSetup.cs`; `server/src/Orvano.Wire/Mcp/McpPrompts.cs` | The skill resources, the instructions, `scaffold_app` |
| `cli/Orvano.Cli/Commands/Skills/` | `SkillCommands` (install, update), `SkillAgents` (table, detection), `SkillInstaller`, `SkillStamp`, `AgentsBlock`, `SkillOutput`, the result records |
| `cli/Orvano.Cli/Orvano.Cli.csproj`, `Cli.cs`, `Core/CliErrors.cs`, `Core/CliJsonContext.cs`, `commands.yaml` | Embed, wiring, `cli.write_failed`, JSON types, the `skill` group |
| `contract/`, `sdks/`, `cli/Orvano.Cli/Generated/`, `website/src/content/docs/docs/cli/commands/index.md` | Regenerated |
| `website/src/content/docs/docs/start/skills.mdx`, `website/samples/typescript/mcp-get-skill.ts`, `website/astro.config.mjs`, `website/tests/docs.spec.ts`, `website/scripts/check-samples.mjs` and its test | Docs (AC-7, AC-24) |
| `deploy/orvano.Dockerfile`, `deploy/smoke-test.sh`, `.github/scripts/ci-changes.sh` | `COPY skills ./skills` beside the `website/samples` copy, before the publish; `get_skill` in the smoke test's MCP tools list; `skills/*` sets `dotnet`, `images`, `web` and `release` |
| `.github/scripts/release-skills.sh`, `.github/workflows/release.yml`, `.github/scripts/release-test.sh`, `RELEASING.md` | The mirror (AC-25, AC-26) |
| Tests | `SkillPackTests`, `SkillEndpointTests` (unit), skill cases in the MCP integration tests, `SkillInstallTests` and `SkillCommandTests` (CLI), pinned counts (*Pinned lists*) |

### Skill format

Front matter, in this order, the `compatibility` text fixed:

```yaml
---
name: orvano-realtime
description: Use when an app must show changes live (rows, files, presence or broadcast) with the Orvano SDKs.
license: MIT
compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
---
```

Body voice: the design system's (plain, second person, sentence case, no exclamation marks), addressed to the agent. A skill points to further reading as `search_docs` queries or docs slugs (`get_doc start/mcp`), never to a URL that may change.

What each skill covers (the samples are a guide; any compiled sample that shows the same calls is fine):

| Skill | When to use | Calls and samples it centres on |
|---|---|---|
| `orvano-quickstart` | Starting any app on Orvano, or the first time in a project | SDK install lines, the client from the server URL and project ID (`typescript/sdk-client.ts`), `orvano login`, `orvano link`, the MCP server, the order to build in, which other skill to read next |
| `orvano-auth-nextjs` | Sign up, sign in, sessions in a Next.js app | `orvano/next` helpers: `next/actions.ts`, `next/proxy.ts`, `next/client-session.tsx`, `next/confirm-page.tsx`; platforms and redirect origins |
| `orvano-auth-flutter` | Sign in in a Flutter app | `orvano_flutter`: `flutter/app.dart`, `flutter/native_sign_in.dart`; app schemes |
| `orvano-schema-design` | Creating or changing tables | `plan_migration` and `apply_migration`, `orvano db migrate new|up`, migration file JSON, columns and relations, `generate_types` and `orvano types` with `typescript/typed-queries.ts` or `dart/typed_queries.dart` |
| `orvano-permissions` | Deciding who may read or write rows and files | rule principals, `set_table_permissions`, `typescript/set-table-rules.ts`, `typescript/set-bucket-rules.ts`, the default deny |
| `orvano-storage-uploads` | Uploading, serving or transforming files | `typescript/upload-file.ts`, `typescript/resumable-upload.ts`, `typescript/signed-url.ts`, `typescript/file-column.ts` |
| `orvano-realtime` | Live updates, presence, broadcast | `typescript/realtime-sdk.ts`, `next/realtime-hook.tsx`, `flutter/realtime_stream.dart`, room rules |
| `orvano-functions` | Writing, deploying and calling functions | `orvano functions create|deploy`, triggers, secrets, `typescript/call-function.ts`, `typescript/function-trigger-handler.ts` |
| `orvano-deploy-site` | Putting a static front end online | `orvano sites deploy` (`--prod`, `--spa`), build folders per framework, preview and production URLs |
| `orvano-email` | Sending email to users | topics and templates, `typescript/send-topic-email.ts`, `typescript/send-template-email.ts`, server keys only |
| `orvano-debugging` | A call fails or the app misbehaves | problem codes and hints, request IDs, `explain_error`, `get_logs`, `orvano logs`, `typescript/handle-problem.ts` |

Every skill's checklist includes, where it applies: types regenerated after a schema change, rules set on every new table and bucket, no server key, agent token or secret in app code, and the app builds.

### Destinations

| `--agent` | Agent | Folder | Markers in the root (any one) |
|---|---|---|---|
| `claude` | Claude Code | `.claude/skills/` | `.claude/`, `CLAUDE.md` |
| `codex` | OpenAI Codex | `.agents/skills/` | `.codex/` |
| `cursor` | Cursor | `.cursor/skills/` | `.cursor/`, `.cursorrules` |
| `copilot` | GitHub Copilot | `.github/skills/` (AC-11) | `.github/copilot-instructions.md`, `.github/instructions/` |
| `gemini` | Gemini CLI | `.gemini/skills/` (AC-11) | `.gemini/`, `GEMINI.md` |
| `windsurf` | Windsurf | `.windsurf/skills/` | `.windsurf/`, `.windsurfrules` |
| `agents` | Any agent that reads `AGENTS.md` or `.agents/skills/` (Codex, Copilot, Gemini, Amp, Goose and others) | `.agents/skills/` and the `AGENTS.md` block | `AGENTS.md`, `.agents/` |

A marker is checked in the root folder only. The summary line uses a short name for each agent, in table order: Claude Code, Codex, Cursor, Copilot, Gemini CLI, Windsurf and "Agents (AGENTS.md)" (amendment of 2026-12-14: AC-16's example already used the short names).

### Stamp

- The written text is the pack text with `metadata:`, `  orvano-version: "<v>"` and `  orvano-digest: "sha256:<hex>"` inserted before the closing `---` line of the front matter.
- Digest input: the file's text with `\r\n` turned into `\n` and the one line that matches `^  orvano-digest: "sha256:[0-9a-f]{64}"$` removed; SHA-256 over its UTF-8 bytes, lowercase hex.
- Before parsing, a byte order mark is dropped and `\r\n` turned into `\n`. The front matter is the lines between a first line that is exactly `---` and the next line that is exactly `---`.
- A stamp is valid when the front matter's last three lines are exactly `metadata:`, `  orvano-version: "<v>"` (`<v>` without `"`) and `  orvano-digest: "sha256:<64 lowercase hex>"`, and no other line starts with `metadata:` or `  orvano-`. Anything else (a moved line, an extra metadata key, a broken front matter) is no valid stamp. A file with a valid stamp is edited when its digest input hashes to anything else.
- The `AGENTS.md` block uses the same digest over the text between the start line and the end line (both excluded), with line endings normalized.

### Sync rules

| On disk | Pack has the skill | Outcome | With `--force` |
|---|---|---|---|
| missing | yes | `installed` | `installed` |
| stamped, not edited, same text | yes | `unchanged` | `unchanged` |
| stamped, not edited, other text | yes | `updated` | `updated` |
| stamped, edited | yes | `kept` (`edited`) | `replaced` |
| no valid stamp, text equals the pack's | yes | `updated` | `updated` |
| no valid stamp, other text | yes | `kept` (`not_from_orvano`) | `replaced` |
| a folder where the file goes, or the write fails | yes | `failed` | `failed` |
| stamped, not edited | no | `removed` | `removed` |
| stamped, edited | no | `kept` (`edited`) | `removed` |
| no valid stamp, `orvano-*` | no | left alone, not reported | left alone |

"Same text" compares what would be written (with the new version and digest) on normalized text, so a version change alone is `updated` and line endings alone are `unchanged`.

### AGENTS.md block

```text
<!-- orvano-skills:start version="0.3.0" digest="sha256:…" -->
## Orvano skills

This project uses Orvano. Before you work on a part below, read its skill in .agents/skills/<name>/SKILL.md and follow it.

- orvano-quickstart: <description>
- …one line per skill, in name order…
<!-- orvano-skills:end -->
```

### Tool text

`get_skill`: "Read an Orvano skill: step by step instructions for one job, with the exact SDK calls, common mistakes and a checklist to run before you finish. Read orvano-quickstart first. Skills: orvano-quickstart, orvano-auth-nextjs, orvano-auth-flutter, orvano-schema-design, orvano-permissions, orvano-storage-uploads, orvano-realtime, orvano-functions, orvano-deploy-site, orvano-email, orvano-debugging. Pass name. The skill matches this server's version."

### Errors

| Code | Status or exit | When |
|---|---|---|
| `skills.skill_not_found` | `404` | `skill.get` with a valid name the pack lacks |
| `request.validation_failed` | `400` | a name off the grammar or too long |
| `cli.usage` | exit `2` | an unknown `--agent` |
| `cli.input_invalid` | exit `6` | `--dir` names no folder |
| `cli.write_failed` (new) | exit `1` | a file could not be written or deleted, or a folder stands where a file goes; names every path, hint "Check the paths are files you can write, then run the command again." |

### API surface

| Endpoint | Method | Inputs | Outputs | Auth | Errors |
|---|---|---|---|---|---|
| `/v1/skills` (`skill.list`) | GET | `Orvano-Project` | `version`, `data[]` (`name`, `description`, `uri`) | viewer and up, any agent token | `project.required`, `project.not_found` |
| `/v1/skills/{name}` (`skill.get`, tool `get_skill`) | GET | `name` (path, grammar) | summary fields, `version`, `markdown` | the same | `404` `skills.skill_not_found`, `400` `request.validation_failed` |
| `orvano skills install` | CLI | `--agent`, `--dir`, `--force`, `--dry-run`, `--json` | files and outcomes | none | `cli.usage`, `cli.input_invalid`, `cli.write_failed` |
| `orvano skills update` | CLI | the same | the same | none | the same |
| `orvano skills list`, `get <name>` | CLI (generated) | `name` | the operations' answers | a saved credential | the operations' errors |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| install, update | the skills' text | the pack embedded in the CLI binary (AC-9) |
| install, update | `orvano-version` | `CliHost.Version` (the CLI's `InformationalVersion`, stamped per release, spec 0029) without a `+<build>` suffix |
| install, update | the digest | computed (*Stamp*) |
| install | the agents | `--agent`, else markers in the root, else `agents` |
| install, update | the root | `--dir`, else the folder `ProjectRoot.Find` recognises, else the nearest `.git` folder's parent, else the working folder |
| update | the folders | stamped `orvano-*` skills found under *Destinations* folders, and the `AGENTS.md` block |
| AGENTS.md block | each skill's line | the pack's `name` and `description` |
| `skill.list`, `skill.get` | `version` | the entry assembly's `InformationalVersion`, as `McpServerSetup` reads it for server info |
| `skill.get`, resource read | `markdown` | the pack embedded in the Ai module |
| `get_skill` | its description | fixed text, checked against the pack by a test |
| mirror | the files | `skills/` at the tagged commit; the tag `v<version>` from the release tag; whether the default branch moves from the highest existing `v*` tag |
| summary lines, `--json` `agents` | agent names, order | the *Destinations* table order and Agent column |

### Key invariants

- `skills/` is the one source: no copy of a skill lives anywhere else in the repo, and the CLI, the server and the mirror carry it byte for byte (AC-9, AC-25).
- Every program fence in a skill is a compiled sample's text (AC-4).
- The installer never changes a file it did not write unless `--force` is given, never writes outside `<root>/<folder>/<name>/SKILL.md` and `<root>/AGENTS.md`, and never deletes anything but a stamped, unedited `orvano-*/SKILL.md` and the then empty folder (or, with `--force`, an edited one).
- `get_skill` has no second code path: it is `skill.get` through the `/v1` pipeline.

### Security model

The skills are public text with no secret; reading them changes nothing and writes no audit row or event, like the docs operations (spec 0069). `skill.list` and `skill.get` take the same marks as `doc.get`: any member of the project, any agent token of the project, the project from `Orvano-Project`. The name grammar and an exact dictionary lookup keep any path out of the server. The CLI writes only fixed names from the embedded pack into fixed folders under a root the person chose; a symlinked folder is followed (people link `.agents/skills/` to `.claude/skills/` on purpose) and deduplicated, never refused. Skills teach agents to keep keys and agent tokens out of app code; nothing in a skill tells an agent to fetch from a URL or run a script.

### Configuration required

None. The mirror reuses the release App (`RELEASE_APP_CLIENT_ID`, `RELEASE_APP_PRIVATE_KEY`, spec 0077), installed on one more repository.

### Pinned lists

Update each list this changes, from main's current values: `ContractCatalogTests`, `ContractDocumentTests`, `ApiStartupTests`, `RoleCoverageTests`, `AgentTokenScenarioTests`, `McpUnitTests` and `McpConventionTests` (tool count plus one, resource and template counts), the smoke test's MCP tools list (`get_skill`), SdkGen `ReaderTests`, `CliMapTests`, `GeneratedTreeTests`, `DevAssetTests` (unchanged unless the csproj check counts embeds), `DocsPackTests` (page count plus one), the docs sidebar test, and `contract export --check` and the SdkGen `--check`.

### Critical test scenarios

- Pack: the real `skills/` passes every rule and a fixture breaking each rule fails with its message, verifies **AC-1** to **AC-5**; every `orvano` line parses, verifies **AC-6**; the sample check counts skill markers, verifies **AC-7**; both assemblies equal the folder, verifies **AC-8**, **AC-9**.
- Install in scratch folders, one per agent (markers only), then with `--agent` for each and with none (fallback): the right folders, stamps and the `AGENTS.md` block, Copilot and Gemini skipped when covered, a symlinked `.agents/skills` written once, verifies **AC-10** to **AC-12**, **AC-14**, **AC-17**.
- Update over an edited copy: edited kept, untouched updated after a version change, a skill gone from the pack removed, `--force` replaces, an `AGENTS.md` with text around the block keeps it byte for byte, broken markers kept, a folder in a file's place gives `cli.write_failed` after the rest, nothing installed says so, verifies **AC-13** to **AC-16**.
- `--dry-run` touches nothing (the folder tree hashes the same before and after), `--json` shape, verifies **AC-16**.
- Server: `skill.list` and `skill.get` with a viewer, an agent token, a key (`403` on management), an unknown name, a bad name, verifies **AC-18**, **AC-19**; through a real `/mcp` with an agent token `get_skill` and `resources/read` answer the same text, a CLI login gets `401`, verifies **AC-20**, **AC-21**; instructions length and prompt golden, verifies **AC-22**.
- Generated `orvano skills list|get` exist beside `install|update`, verifies **AC-23**.
- Docs page, sample, error lists, verifies **AC-24**; `release-test.sh` mirror cases and a dry run that never pushes, verifies **AC-25**, **AC-26**.

## Build plan

Tracer Bullet: one skill end to end first, then the rest of the surface, then the content.

1. The thread: `skills/orvano-quickstart/SKILL.md`, `README.md`, `LICENSE`; `Orvano.Wire.Skills.SkillPack`; the embeds in both projects; `SkillPackTests` with every format and sample rule; `check-samples.mjs` counting markers, satisfies **AC-1** to **AC-5**, **AC-7** to **AC-9**.
2. The CLI: `SkillAgents`, `SkillStamp`, `SkillInstaller`, `AgentsBlock`, `SkillOutput`, `orvano skills install|update`, `cli.write_failed`, `SkillInstallTests`, `SkillCommandTests`; update the feature 71 note, satisfies **AC-6**, **AC-10** to **AC-17**.
3. The server: `skill.list`, `skill.get` with `get_skill`, `skills.skill_not_found`, the resources, the instructions and `scaffold_app`; `commands.yaml`; contract export and SDK generation; the pinned lists; integration tests through `/mcp`, satisfies **AC-18** to **AC-23**.
4. The other ten skills, each from the docs pages and compiled samples of its area (adding a sample where none shows a needed call), satisfies **AC-1** to **AC-6**.
5. Docs page and sample, errors, sidebar; Dockerfile and `ci-changes.sh`, satisfies **AC-24**, **AC-9**.
6. The mirror: `release-skills.sh`, `release.yml`, `release-test.sh`, `RELEASING.md`, satisfies **AC-25**, **AC-26**.

## Consequences

**Positive**:
- One folder feeds the CLI, the server, the docs check and the public repo, so the four never drift.
- A skill cannot show a call that does not compile, and cannot name a CLI command that does not exist.
- Agents with only the MCP server get the same guidance as agents with the files.

**Negative / tradeoffs**:
- Program code in a skill must be a whole sample file, so a skill shows a little more code than the one call it needs, and a new call may need a new sample.
- Writing to several agent folders can leave two copies of a skill that an agent reading both folders sees twice; the dedupe rules cover only the documented overlaps.
- Agent folder conventions still move; a new agent or a moved folder needs a release of the CLI.
- The mirror needs a maintainer to create the repo and install the App before the first tagged release that carries this feature.

**Neutral**:
- The CLI binary and the server grow by the pack's size (well under 200 KiB).
- The skills eval harness (feature 72) runs agents against these skills later; this spec checks their form and code, not their effect.

## Amendments

- 2026-12-14, AC-5: a span whose last segment is a file extension names a file, not a member (the `orvano.json` case found while writing the skills).
- 2026-12-14, AC-19 and *Errors*: a name off the grammar answers `request.validation_failed`, the code every request rule answers; `validation.failed` does not exist.
- 2026-12-14, *Destinations*: the summary line uses the short agent names, as AC-16's example does.
- 2026-12-14, AC-25: every release pushes the skills, so `Publish` now gets the release App token and checks the App setup in every run, not only when the CLI channels move. `RELEASING.md` step 10 installs the App on `skills` too, and step 12 creates the repository.
- 2027-01-01, AC-15: an update syncs every folder it found, also when one agent reads two of them (`.claude/skills/` and `.github/skills/`). A `SKILL.md` or `AGENTS.md` that cannot be read is reported as `failed` (AC-13) and hides nothing else; where no other file shows an install, only the unreadable ones are reported. With `--agent copilot` or `--agent gemini` and no skills in that agent's own folder, but in one it also reads (*Destinations*), the run changes nothing and names that folder: "Copilot reads the skills in .claude/skills/, which --agent copilot does not update. Run orvano skills update."

## Follow-up

- [ ] Feature 72: the skills eval harness runs a coding agent against each skill.
- [x] Feature 71: `orvano init --agent` calls `SkillInstaller.Run` (AC-17) and reuses `SkillAgents.Detect` for the MCP config (wired in `InitSkills` by this feature's pull request, which merged after feature 71's).
- [ ] Migration skills (Firebase, Supabase) come later, as the design spec says.
- [ ] Docs that disagree with the code, found while writing the skills (the skills follow the code): `deployments-and-secrets.mdx`, `runtimes-and-builds.mdx` and the comment in `samples/typescript/deploy-function.ts` say `functions.write` lets an agent deploy, but deploy, activate, opening an `invoke` rule and adding a trigger need `admin` (`403` `agent.approval_required`); the column type table in `tables-and-migrations.mdx` still calls `file` "linked to Storage in a later release"; `start/mcp.mdx` lists `generate_types` as ts or dart, the tool also takes cs; the email pages name `/v1/emails`, `/v1/templates` and `/v1/topics`, the paths are under `/v1/email/`; the agent template test send limit is `429` with `Retry-After` in the docs and `rate_limit.exceeded` in the tool text; template variable names are a to z and `_` in the docs, digits too in the tool text.
- [ ] Gaps an agent meets: `platform.create` and `orvano auth providers update` have no agent mark, so a person adds platforms and providers; `orvano functions update` has no invoke flag and there is no `update_function` tool (the skill uses `orvano.json`); static sites have no MCP tools.
- [ ] Reference files beside `SKILL.md` (`references/`) once a skill outgrows 500 lines; the format, the installer's stamp and `get_skill` would need a file list.
