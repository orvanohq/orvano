# 0078. Skills pack: rationale

## Context

Phase 2 ends at feature 80: a coding agent, given only the skills and the MCP server, builds a reference app with auth, a table with permissions, uploads and live updates. The MCP server (specs 0035, 0067, 0069) already tells an agent what it may do and serves the docs, but docs pages are written for people: long, broad, and organised by service. An agent in the middle of a job needs the opposite: one short page per job, with the exact calls, the traps, and a list to check before it stops. The design spec settles the content (eleven named skills, each with when to use it, the SDK calls, common mistakes and a checklist), the delivery (`orvano skills install|update`, the `get_skill` tool) and the home (a public `skills` repo). It does not settle where the text is authored, how it reaches three surfaces from one source, how a copy pins to a version, where each agent reads skills, or how an update avoids destroying a person's edits.

Three forces shape it. First, drift: a skill is only useful while its SDK calls are current, and the project already solved drift for docs by compiling every sample (spec 0004) and for MCP by deriving tools from the served contract (spec 0035). Second, distribution: the CLI is a Native AOT binary that may reference only `Orvano.Wire`, the server embeds the docs for offline, versioned answers (spec 0069), and users pull skills from a public repo directly. Third, the agent landscape moved since the design spec was written: Claude Code, Codex, Cursor, GitHub Copilot, Gemini CLI, Windsurf, OpenCode, Cline, Amp and Goose all read the Agent Skills format (a folder with a `SKILL.md` and YAML front matter), though in different folders, with `.agents/skills/` emerging as a shared location.

Not deciding leaves feature 71 (`orvano init --agent`), feature 72 (the eval harness) and feature 80 without the content they test, and leaves `get_skill` an empty slot in the MCP Discover group.

## Options considered

### Option 1: Author in this repo, embed from one folder, mirror at release (chosen)

`skills/` at the repo root is the only source. The CLI and the Ai module each embed `skills/**/SKILL.md` and read it through one pure reader in `Orvano.Wire`. Program code in a skill is a verbatim copy of a compiled docs sample, checked by a test. The installer stamps each written copy with the version and a digest of its own text; an update replaces only copies whose digest still matches. The release workflow copies `skills/` to `orvanohq/skills` and tags it.

**Pros**:
- One PR changes an SDK call, its sample, the docs and every skill that shows it; CI fails if a skill's code differs from the sample.
- Each binary carries the skills of its own release, so a copy pins to a version with no lookup, offline.
- The stamp lives inside the file, so update needs no lock file that a person could lose or commit wrong.

**Cons**:
- A whole sample file per code block; skills show more code than the single call.
- The public repo is read only, which surprises would be contributors.
- Two csproj embeds of the same glob must stay in step (a test guards it).

### Option 2: Author in the public `skills` repo, fetch at install and serve from a cache

The skills live in `orvanohq/skills`; the CLI downloads a tagged archive, and the server fetches and caches it.

**Pros**:
- Contributors edit skills where users read them.
- Skills can ship between Orvano releases.

**Cons**:
- A self hosted, possibly offline server must reach GitHub to answer `get_skill`.
- Nothing ties a skill's code to the SDK at the same commit; drift returns.
- The CLI gains a network dependency and a trust question (whose archive, which tag).

### Option 3: Generate skills from the docs pages

A generator assembles each skill from tagged sections of the docs `.mdx` pages.

**Pros**:
- No second copy of any prose.

**Cons**:
- Skills and docs have different readers; prose good for one reads badly for the other.
- A generator plus section tags in every page is more machinery than eleven short files.
- Mistakes and checklists have no home in the docs today.

### Option 4: Rules files per agent instead of Agent Skills

Write `.cursor/rules/*.mdc`, `.github/copilot-instructions.md` sections and `AGENTS.md` sections, as the design spec first sketched.

**Pros**:
- Works with agents that predate Agent Skills.

**Cons**:
- Rules load into every conversation, costing context; skills load on demand by their description.
- One format per agent multiplies the installer and the update logic.
- Cursor and Copilot now read `SKILL.md` folders, so the rules route serves almost no one.

## Rationale

Option 1 is the only one that keeps skills correct for the version a person runs, which is the whole value of a skill. It reuses what the project already trusts: the compiled docs samples (so "every SDK call compiles" costs one equality test), the embedded pack pattern of spec 0069 (so the server answers offline and for its own version), the generated CLI commands of spec 0070 and the release App of spec 0077 (so the mirror needs no new secret). The mirror is one way on purpose: the design spec puts skills, SDKs and templates beside each other in one monorepo so one PR can change them together, and a second writable copy would break that.

For destinations, native `SKILL.md` folders replace the rules files (Option 4's cons). Each agent writes to its own documented folder; `.agents/skills/` with an `AGENTS.md` index is the fallback because the most agents read it, and the Copilot and Gemini folders are skipped when a folder they already read is written, to avoid the same skill appearing twice. Markers are checked in the root only, since a marker deep in a tree says little.

For update, the digest inside the stamp makes "did the person edit this?" a local question with a yes or no answer, needing no state outside the file and surviving a `git clone`. Keeping an edited copy is the safe default; `--force` is the explicit way to discard edits. Removing a stamped, unedited skill the pack dropped keeps installs from accumulating dead skills.

`get_skill` is a tool as well as a resource for the reason spec 0069 gave for `get_doc`: several MCP clients do not let the model read resources on its own. Listing the names in the tool's description saves a list call, and a test keeps the list honest.

## Cross check

An independent read on another model (2026-12-14) found 25 points; all were applied: the instruction sentence fits the 1,000 character cap, the name pattern sits on the path parameter, both operations get `commands.yaml` homes, an unstamped copy equal to the pack (from the public repo) updates, normalized comparisons for line endings and byte order marks, an exact stamp shape, writes through symlinks, `failed` outcomes found in dry runs too, the git root fallback, the shared `.agents/skills/` summary, the block's start line in the comparison, no version comparison, the build suffix dropped from the stamp, safe removal, a narrower member chain check, the fence language table, the checklist section's end, the Dockerfile position and smoke list, the real `ci-changes.sh` job names, and the mirror's rerun and prerelease rules.

## References

**Project sources**:
- `docs/design/spec.md`, "Orvano skills" and "MCP server"; `docs/scope/ai.md` row 70
- Spec 0004 (compiled docs samples), 0035 (tools through the `/v1` pipeline), 0069 (the embedded docs pack, `get_doc`), 0070 (generated CLI commands), 0072 (`orvano mcp`), 0077 (the release App and channel repos)

**Practices & standards**:
- The Agent Skills format: required `name` and `description`, optional `license`, `compatibility` and a string `metadata` map, names of lowercase words joined by hyphens matching the folder, `SKILL.md` under 500 lines
- Content addressed change detection (a digest of the written text) for safe regeneration of files people may edit

**Links** (checked on 2026-12-14):
- Agent Skills specification: https://agentskills.io/specification
- Claude Code skills: https://code.claude.com/docs/en/skills
- Codex skills: https://learn.chatgpt.com/docs/build-skills
- GitHub Copilot agent skills: https://docs.github.com/en/copilot/concepts/agents/about-agent-skills
- Gemini CLI skills: https://geminicli.com/docs/cli/skills/
- Goose skills: https://goose-docs.ai/docs/guides/context-engineering/using-skills
- Cursor skills (from the search listing, page not fetched): https://cursor.com/docs/context/skills
- Windsurf skills (from the search listing, page not fetched): https://docs.windsurf.com/windsurf/cascade/skills
