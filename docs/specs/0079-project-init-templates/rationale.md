# 0079. Project init and templates: rationale

## Context

Phase 2 ends with feature 80: a coding agent builds a reference app from only the skills and the MCP server. The first thing that agent (or a person) needs is a folder that knows its project, a config file `orvano plan` agrees with, a starting app on the right SDK, and an editor that can reach the project's MCP server. Today that takes `orvano login`, `orvano link`, `orvano pull`, copying an example, and editing an editor settings file by hand from the local MCP docs page.

The design spec names `orvano init [--template flutter|next|dart] [--agent]` and the public `templates` repo, and says the editor's MCP config holds "a scoped agent token that `orvano init --agent` creates". Since then spec 0072 shipped `orvano mcp`, which issues a session agent token from the CLI login in memory, and spec 0063 shipped OAuth for remote clients; both make a stored token unnecessary, and a token in a project file is a secret at rest that people commit by accident. Spec 0075 made `orvano.json` and its single builder `ConfigExport`; spec 0078 (feature 70, built in parallel) owns installing the skills and detecting which agents a folder uses.

The forces: `init` writes into people's folders and their agents' settings (a wrong merge destroys someone's config, a path escape writes outside the folder), the templates must never fall behind the SDKs (agents copy whatever they see), `init` must run unattended for agents (`--no-input`, `--json`), and the public `templates` repo does not exist yet: nothing may depend on it being there.

## Options considered

### Option 1: Templates in this repo, embedded in the CLI, mirrored by the release (chosen)

`templates/<name>/` holds each template; the CLI embeds them as it already embeds the function starters (spec 0055) and the dev stack files (spec 0059); each release pushes the same tree with a checksum manifest to `OrvanoHQ/templates` at the tag.

**Pros**:
- Works offline and on first run; no download, so no archive unpack, checksum or pinning code in the CLI.
- A template is always the one built and tested with that CLI and SDK version, in the same pull request as an SDK change.
- The public repo is a mirror for browsing and forking; until it exists, nothing breaks (the push is a dry run).

**Cons**:
- A template fix needs a CLI release.
- The binary carries the templates (small: source files only, no platform folders, no lockfiles).

### Option 2: Fetch the template from the public repo at init time

`init` downloads `OrvanoHQ/templates` at the tag matching its version, checks the manifest's hashes and unpacks it.

**Pros**:
- Template fixes could ship without a CLI release (by moving a ref, which then breaks the version pin).

**Cons**:
- Needs network, a pinned ref, checksums, a safe unpack with size caps and an offline fallback, all security critical code at the Beta tier, for content we build ourselves anyway.
- Cannot work until the public repo exists, which the maintainer creates by hand.
- Two sources of truth (repo and mirror) to keep in step for development builds.

### Option 3: Generate apps with the frameworks' own tools

`init` runs `create-next-app` or `flutter create` and patches the result.

**Pros**:
- Always the framework's current skeleton.

**Cons**:
- Starts other programs and needs network and toolchains at init time; the result drifts with each tool release, so CI cannot pin what an agent sees.
- Patching generated code is brittle.

### Option 4: No `orvano.json` from `init` beyond a minimal document

`init` writes `{"$schema", "version": 1, "database": {...}}` (spec 0075's follow up suggestion).

**Pros**:
- A short file.

**Cons**:
- For a project that already has migrations, `orvano plan` then fails with `cli.migrations_not_in_files`; a person adding a section later must know every current value.
- Rejected for AC-6: `init` writes what `pull` writes, so the first `plan` is clean, with one code path.

## Rationale

Option 1 removes the hardest, riskiest part of the row (download, verify, unpack) while still giving the public repo: a release mirror is a few lines in a workflow that already pushes to other repos with the release App (spec 0077). Embedding matches two patterns the CLI already has, and CI can build and run each template against the SDK test server in the same pull request that changes an SDK, which is what keeps agents from copying stale code. The fetch path stays a follow up for third party templates, where it is actually needed, and the mirror's manifest is already the format it would check.

For the agent setup, writing an `orvano mcp` stdio entry (or the remote `/mcp` with OAuth) is strictly better than a stored token: nothing secret lands in a committed file, revocation and expiry stay with the session (spec 0072), and the committed entry works for every teammate with their own login and link. The merge rules are deliberately conservative (never rewrite JSON with comments or TOML we did not write, markers for our `AGENTS.md` block) because these files belong to the person and their other tools. Detection and skills come from feature 70's code, so there is one detector and one installer.

## References

**Project sources**:
- `docs/design/spec.md`, AI native layer and CLI table
- Specs 0031 (link, the CLI rules), 0055 (embedded starters), 0059 (embedded dev files), 0063 (OAuth for agents), 0072 (`orvano mcp`), 0075 (`orvano.json`, `ConfigExport`, `pull`), 0077 (release App pushes), 0078 (skills installer and detection)
- `website/src/content/docs/docs/start/local-mcp.mdx`: the per editor settings checked when spec 0072 shipped

**Practices & standards**:
- Write to a temporary file and rename, so a file is never half written and a link at the target is replaced, not followed
- Never store a bearer token in a project file; prefer short lived tokens minted at use

**Links**:
- Claude Code MCP project scope (`.mcp.json`): https://code.claude.com/docs/en/mcp
- Claude Code memory (`CLAUDE.md` imports, `AGENTS.md`): https://code.claude.com/docs/en/memory
- VS Code MCP configuration: https://code.visualstudio.com/docs/copilot/reference/mcp-configuration
- Gemini CLI MCP servers and trusted folders: https://geminicli.com/docs/tools/mcp-server/ · https://geminicli.com/docs/cli/trusted-folders/
- Gemini CLI context file names: https://geminicli.com/docs/cli/gemini-md/
