# Verify: Docs site complete · spec 0099

Checked on 2026-12-22 on this branch: the site built with `pnpm --filter @orvano/website build` and served with `astro preview` on a free port, and a real Orvano from `tools/Orvano.SdkTestServer`.

## Steps

- [x] Follow `docs/start/first-app` with the CLI built from this branch and its own config folder: `projects create`, `link`, `whoami`, `db migrate new`, the page's migration, `db migrate up`, `types --lang ts`, then `node first-app.ts`. It printed the four lines the page shows; the second user saw 0 notes. The first draft listed as a guest, which answers `404` `db.table_not_found`, so the page and the sample changed → AC-18
- [x] The `orvano-types.ts` in `samples/typescript/first-app/` is the file that run wrote → AC-18
- [x] Every row of the inventory's *Wrong or stale* and *Thin* tables read against the code and corrected → AC-16, AC-17
- [x] Each line of `docs/start/known-gaps` read against the code and the scope's Deferred lists → AC-22
- [x] axe (WCAG A and AA) over all 134 docs pages, not only the ones the suite names: one page failed (a wide table with nothing to focus) and is fixed → AC-23
- [x] A review by a fresh model against the code: seven findings, all fixed (*Review* in [rationale.md](rationale.md))
- [x] `git diff origin/main --name-status -- website/src/content/docs`: no page deleted or renamed → AC-2
- [x] The changed path lists of `ci-changes.sh` by hand: `README.md`, `deploy/README.md`, a skill, `console/src`, `server/src` turn on `docs_e2e`; `docs/scope`, a server test and `AGENTS.md` do not → AC-11, AC-15
- [ ] Live at `orvano.dev/docs`: left open. No workflow deploys the site, since the deploy needs a token only the maintainer can create

## Covered by tests, not by hand

- The sidebar in order, the folded groups, the "View as Markdown" link: `website/tests/docs.spec.ts` → AC-1, AC-3, AC-4
- The generator, the page map and its refusals, every operation once, escaping, the event list: `tools/Orvano.SdkGen.Tests/ReferenceTests.cs`; drift: `generate --check` in CI → AC-5 to AC-11
- The sets, the exclusions and every page as Markdown: `website/tests/llms.spec.ts`, `website/scripts/llms-config.test.mjs` → AC-12
- Golden queries through the real search box: `website/tests/search.spec.ts` → AC-13
- Links in every page, `.md` twin and `llms*.txt`, docs addresses in the rest of the repository, and the folders the build writes: `website/tests/links.spec.ts` → AC-14, AC-15, AC-24
- Settings: `cli/Orvano.Cli.Tests/DocsSettingsTests.cs` → AC-19. MCP tools and deliverable events: `server/tests/Orvano.UnitTests/DocsTablesTests.cs` → AC-20, AC-21. The docs pack's links: `DocsPackTests` → AC-25
