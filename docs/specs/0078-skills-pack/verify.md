# Verify: Skills pack · spec 0078

These steps run the `orvano` CLI built from this checkout (`cli/Orvano.Cli/bin/Debug/net10.0/orvano`, version `0.3.0-dev`) in scratch folders, each a fresh `git init`, and a real `orvano` from `tools/Orvano.SdkTestServer` (Postgres 17 in Docker) for the server half. The MCP reads use `website/samples/typescript/mcp-get-skill.ts` with Node 26 and an agent token issued by the test server's admin.

## Install, one folder per agent

- [x] A folder with `.claude/` → 11 files in `.claude/skills/`, summary "Claude Code: 11 skills in .claude/skills/ (orvano 0.3.0-dev)." → AC-10, AC-12
- [x] `.codex/` → `.agents/skills/` ("Codex"); `.cursorrules` → `.cursor/skills/`; `.github/copilot-instructions.md` → `.github/skills/`; `GEMINI.md` → `.gemini/skills/`; `.windsurf/` → `.windsurf/skills/` → AC-10, AC-12
- [x] `AGENTS.md` holding "# My project … Keep this." → `.agents/skills/` and the block appended, the old text kept byte for byte → AC-10, AC-14
- [x] No marker → `.agents/skills/` and a new `AGENTS.md` with the block (the fallback) → AC-10
- [x] Each `SKILL.md` ends its front matter with `metadata:`, `orvano-version: "0.3.0-dev"` and an `orvano-digest` → AC-13
- [x] `--agent nope` → usage error listing the ids; `--dir /nope` → `cli.input_invalid` with its hint → AC-15

## Update over an edited copy

- [x] Edited `orvano-email`, a foreign `orvano-realtime`, an edited copy of a retired skill (`orvano-old`) and text after the `AGENTS.md` block, then `update --dry-run` → three "Dry run: would keep …" lines with the right reasons, and the folder tree hashes the same before and after → AC-13, AC-16
- [x] `update` → the same three `Kept` lines, exit 0, the text after the block untouched → AC-13, AC-14, AC-16
- [x] `update --force --json` → one JSON document (`root`, `version`, `agents` `["codex","agents"]`, `files`), `orvano-email` and `orvano-realtime` replaced, `orvano-old` removed, an `orvano-*` folder with no `SKILL.md` left alone → AC-13, AC-16
- [x] A folder where `.claude/skills/orvano-email/SKILL.md` goes → every other skill written, then `cli.write_failed` naming that path with its hint (exit 1) → AC-15
- [x] `orvano skills --help` lists `install`, `update` and the generated `list` and `get <name>` → AC-23

## Server and MCP

- [x] `orvano skills list` with the test server's CLI login → the eleven names, descriptions and `orvano://skills/<name>`, in name order → AC-18
- [x] `orvano skills get orvano-realtime --json` → its `markdown` equals `skills/orvano-realtime/SKILL.md` byte for byte → AC-19
- [x] `orvano skills get orvano-nope` → `skills.skill_not_found` with the hint "Call skill.list (GET /v1/skills) for the skill names." → AC-19
- [x] `node mcp-get-skill.ts orvano-realtime` with an agent token → "orvano-realtime for Orvano 0.3.0-dev", "The resource matches the tool." and the skill's Markdown → AC-20, AC-21
- [x] `node mcp-get-skill.ts orvano-nope` → "get_skill refused: skills.skill_not_found …" with the hint and a request ID → AC-19, AC-20
- [x] The same sample with the CLI login token → `401` `mcp.agent_token_required` before any tool runs → AC-20

## Covered by tests, not by hand

- Every format rule on the real pack and a broken fixture per rule, sample text equality, the eleven names, both embedded packs equal `skills/`: `SkillPackTests`, `SkillLint` → AC-1 to AC-5, AC-8, AC-9
- Every `orvano` line in a fence parses against the real command tree: `SkillCommandTests` → AC-6
- Sample markers count as shown: `check-samples.test.mjs` → AC-7
- Markers, shared folders, symlinks, roots, stamps, the sync table, CRLF, broken block markers, dry run, JSON: `SkillInstallTests` → AC-10 to AC-17
- `skill.list`, `skill.get`, a key refused, bad and unknown names, `get_skill`, the resources and template, the instructions and `scaffold_app`, CLI logins and keys refused on `/mcp`: `SkillTests`, `SkillEndpointTests`, `McpResourcePromptTests`, `McpUnitTests` → AC-18 to AC-22
- The mirror: pack, push to a bare repository, the rerun skip, a changed tag refused, an older version leaves `main`, only `Publish` pushes: `release-test.sh` → AC-25, AC-26
