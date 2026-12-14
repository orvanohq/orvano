# Verify: Machine readable docs · spec 0085

These steps build the docs site from this checkout and read it the way an agent does. Run `pnpm --filter @orvano/website build`, then `pnpm exec astro preview --port <free port>` in `website/` (port 3200 may be another session's), and read the files with `curl -i`. Stop your preview with `pnpm exec astro preview stop` afterwards.

## Steps

- [x] The build writes `dist/llms.txt`, `dist/llms-full.txt`, `dist/llms-small.txt`, eleven `dist/_llms-txt/<group>.txt` files and one `.md` file per page (86, "Docs for agents" included) → AC-1, AC-4, AC-6
- [x] `curl -i /llms.txt`: `text/plain`, opens with `# Orvano` and the blockquote, the preamble names the six pages the small file leaves out, then `## Start here` to `## SDKs` in sidebar order, then `## Documentation Sets`, `## Notes`, `## Optional` → AC-2
- [x] Follow three links from the index (the overview `docs.md`, a nested page such as `docs/realtime.md`, the generated `docs/cli/commands.md`): each answers `200` with `text/markdown`, opens with `# <title>` and the description as a quote, and its code blocks keep their blank lines exactly as the sample files have them → AC-6, AC-7, AC-9
- [x] `curl -i /llms-full.txt`: `text/plain`, opens with the full `<SYSTEM>` line, ends with no final newline, and holds no `import` line, no `<Sample`, no "Section titled" text and no HTML comment outside code → AC-3
- [x] `curl -i /llms-small.txt`: `text/plain`, the abridged `<SYSTEM>` line, no `# Errors` or `# Command list` page heading, and at most 80 percent of the full file's size → AC-5
- [x] `curl -i /_llms-txt/database.txt`: `text/plain`, opens with `<SYSTEM>Database: The Database pages of the Orvano docs.</SYSTEM>`; `/_llms-txt/nope.txt` answers `404` → AC-4
- [x] Open `/docs/start/docs-for-agents/` in a browser: the page sits after "Skills for coding agents" in Start here, shows the sample, and its head carries `<link rel="alternate" type="text/markdown" href="/docs/start/docs-for-agents.md">`; the 404 page has no such link → AC-7, AC-15
- [x] Break a page on purpose (a trailing comma in a `json` block, `GET /v1/nope` in an `http` block, `orvano storage bukets list` in a `bash` block): `pnpm --filter @orvano/website lint` names the first two with file and line, and `dotnet test --project cli/Orvano.Cli.Tests --filter-class "Orvano.Cli.Tests.DocsCommandLineTests"` names the third; undo the change → AC-10, AC-11, AC-12
- [x] `git diff --name-only origin/main... | .github/scripts/ci-changes.sh` on a change to one `.mdx` page turns on `dotnet`, `web`, `docs_e2e` and `images`; a change to `patches/` turns on every Node job and `images` → AC-14

## Covered by tests, not by hand

- The index, every page's parity with `llms-full.txt`, the sets, the small file, the leaks, the content types, the head link and every sample and starter byte for byte in a tagged fence: `website/tests/llms.spec.ts` → AC-2 to AC-9
- The inline checks and their fixtures: `website/scripts/check-samples.test.mjs` (`inline-good`, `inline-bad`) → AC-10, AC-11, AC-13
- The command extractor (continuations, operators, `$(...)`, comments, quotes and empty words, placeholders, an indented fence, heredocs, line numbers) and the real docs: `DocsCommandLineTests` → AC-12, AC-13
- The server's docs pack still embeds every page, the new one included, and the search golden set holds: `DocsPackTests` → AC-15
- The sample compiles under `samples:check`; it cannot run until the site is live (feature 90) → AC-15
