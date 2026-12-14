# Review, feat/machine-readable-docs, 2026-12-14

**Reviewed by**: Sonnet 5.5 (author on same family; fresh context)
**Scope**: 33 files, branch vs main
**Verdict**: Approve with nits

## Summary
Adds llms.txt, llms-full.txt, llms-small.txt and per group sets via starlight-llms-txt 0.12.0 (exact pin, pnpm patch), a per page `/<id>.md` route reusing the plugin renderer, and inline json/yaml/http/orvano command checks. I ran the node tests (31 pass), `check-samples.mjs`, a clean website build, `llms.spec.ts` plus `docs.spec.ts` (126 pass) and a simulated Docker frozen filtered install; all green. No blockers or majors.

## Minor
### 🟡 Command extractor silently skips wrapped commands, `website`-wide, `cli/Orvano.Cli.Tests/DocsCommandLineTests.cs:~160-205`
**Problem**: Only commands whose first non assignment word is `orvano` count. `sudo orvano`, `time orvano`, `env X=1 orvano`, `if ...; then orvano`, `for ...; do orvano ...` (word `do`/`then` is first after `;`), and backtick substitution are never checked. A fence closing line indented 4+ spaces (nested list) never closes the fence, so the rest of the page is read as shell.
**Why it matters**: False negatives only, but the `found >= 100` guard will not notice them.
**Suggested fix**: Skip leading `do`/`then`/`else`/`time`/`sudo` words, and optionally treat a >3 space fence close as a close when the open fence was indented equally.

### 🟡 Quoted values that look like redirections truncate args, `DocsCommandLineTests.cs` (`Redirection` regex use)
**Problem**: Redirection detection runs on the unquoted word text, so `--filter ">5"` or `--data '<5'` ends the argument list silently (placeholders are exempted, other `<`/`>` words are not).
**Suggested fix**: Track whether a word was quoted in `Commands` and only treat unquoted words as redirections.

### 🟡 Playwright config can pass or fail against another worktree's server, `website/playwright.config.ts:35-39`
**Problem**: `reuseExistingServer: !CI` picked up a stale preview on port 3200 (another worktree) and all llms tests failed with 404 until I used another port. Locally it can also pass vacuously against someone else's build. Pre-existing, but this feature adds the first tests that depend on new build output.
**Suggested fix**: Leave as is for CI; note it in website/AGENTS.md. Do not commit the untracked `website/playwright.local-3291.config.ts`.

### 🟡 Tests are partly self referential, `website/tests/llms.spec.ts:245-272`
AC-8 (`.md` is a slice of llms-full.txt) compares output of the same function with the same options, so it holds even if the patch broke blank lines. AC-9 (samples byte for byte, many with blank lines) is what really guards the patch. The 80% bound in AC-5 (line 208) is loose. No test pins diff marker or terminal frame output (no page uses `diff` today, so low risk).
**Suggested fix**: Add one assertion that no fenced block in llms-full.txt contains `\n\n\n`.

## Nits
- ⚪ `deploy/orvano.Dockerfile:11` comment line exceeds the file's wrap width.
- ⚪ `website/AGENTS.md` not updated for `llms.config.mjs`, `sidebar.mjs`, `routeData.ts`, `[...slug].md.ts` (a /sync item).
- ⚪ `website/scripts/check-samples.mjs:~74` `contractOperations` is declared before `httpMethods` const is initialised; it works only because it is first called later.

## Checked and fine
- Patch (`patches/starlight-llms-txt@0.12.0.patch`): runs after the diff marker pass, so `+`/`-` markers are kept (it reads the mutated first text child); terminal frame label is removed before it and lives in figcaption, outside `code`; only `code.children` is replaced with text, so no output change for diff or terminal frames except blank line collapse, which is the intent. Lockfile hash matches (frozen install succeeded).
- Docker: `COPY patches/` is present before the filtered `pnpm install --frozen-lockfile --filter @orvano/console...`; I reproduced that exact install in a scratch copy and it succeeds (no unused patch error even though website is outside the filter). `.dockerignore` does not drop `patches/`.
- ci-changes.sh: `patches/*` in `node_root` turns on web, console_e2e, docs_e2e, sdk_integration, images, release. Docs pages (md and mdx) now set dotnet and images (the md branch `continue`s, so the explicit case was needed and is right). `website/llms.config.mjs`, `sidebar.mjs`, `astro.config.mjs`, tests are under `website/*` so web and docs_e2e run; the server docs pack and image copy only `website/src/content/docs` and `website/samples`, so no extra mapping needed. Job names unchanged.
- Request matcher: `{param}` segments, `…`/`...` placeholders, query stripped, method checked; contract has no `{id}:action` style paths so no false positives; the whole docs tree passes.

## Strengths
- Reuses the plugin's own renderer for `.md` so the page and llms-full cannot drift; pinned exactly, with the reason in the route header.
- Failing loudly at config load for a sidebar slug with no page or a page with no title.
- Extractor has thorough unit cases (heredocs, continuations, `$(...)`, placeholders).

## Test coverage
Good: node tests for llms config and check-samples fixtures (good and bad), 12+ Playwright blocks per AC, C# tests for the extractor and the real command tree. Gaps are the minor ones above.
