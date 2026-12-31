# 0085. Machine readable docs: `llms.txt`, `llms-full.txt` and `llms-small.txt` from `starlight-llms-txt`, every page as Markdown through the plugin's own renderer, and CI checks for what an agent copies

**Date**: 2026-12-14
**Status**: Accepted
**Amended by**: [0099](../0099-docs-site-complete/index.md) (2026-12-22): the sidebar's groups, and so the sets of AC-4, are the ones of spec 0099; AC-5 also leaves out the generated API reference and event list, and the *Index preamble* names them by their first page; "Docs for agents" (AC-15) is in the group AI agents.

## Summary

The docs site gains the three files agents look for at the site root: `llms.txt` (an index of every page, grouped like the sidebar, each linked as Markdown), `llms-full.txt` (every page in one file) and `llms-small.txt` (the same, without the generated reference lists and the console tours). They come from the `starlight-llms-txt` plugin (a Starlight add on that renders each page and turns it back into Markdown) on every docs build, so they never drift from the site.

Every page is also served as Markdown at its own address plus `.md` (`/docs/start/mcp.md`), made by the very function the plugin uses for `llms-full.txt`, so the page file and the full file always say the same thing. A test proves it, and proves that each code sample a page shows reaches the Markdown byte for byte as the file CI compiled. CI also starts checking the short snippets written straight into pages: JSON and YAML must parse, every `orvano` command must exist in the CLI, and every `/v1` request line must name a real API operation.

## Requirements

**User stories**:

- As an AI coding agent, I want one well known file that lists every Orvano docs page with a Markdown link and a one line summary, so that I can find the page I need without crawling HTML.
- As an AI coding agent with a large context window, I want the whole docs in one Markdown file, and a smaller one when my window is tighter, so that I can load Orvano's docs in one fetch.
- As an AI coding agent, I want any docs page as clean Markdown at a predictable address, so that I read the same text a person reads, with no navigation, scripts or markup.
- As a developer copying a snippet an agent gave me, I want every code sample, command and request in the docs to be checked by CI, so that what I paste works.

**Acceptance criteria**:

*The three files*

- **AC-1** (plugin): `website` depends on `starlight-llms-txt` pinned to the exact version `0.12.0` (no range, because AC-6 imports one of its source files), registered in `astro.config.mjs` as a Starlight plugin with the options of *Plugin options*. One pnpm patch (`patches/starlight-llms-txt@0.12.0.patch`, listed under `patchedDependencies` in `pnpm-workspace.yaml`) changes its renderer in one place: Expressive Code writes an empty code line as a block holding a newline, which the plugin's HTML to Markdown step turned into two blank lines, so the patch flattens each code block's lines to their text joined by one newline. Without it no sample survives AC-9. `pnpm --filter @orvano/website build` writes `dist/llms.txt`, `dist/llms-full.txt`, `dist/llms-small.txt` and one `dist/_llms-txt/<set>.txt` per sidebar group. Nothing else builds them: a docs deploy (feature 90) ships what the build wrote.
- **AC-2** (`llms.txt` index): `llms.txt` opens with `# Orvano` and the blockquote `> Orvano is a backend you host yourself, built so AI coding agents can use all of it.`, then the *Index preamble* text, then one `## <group>` section per sidebar group in sidebar order, each listing that group's pages in sidebar order as `- [<title>](https://orvano.dev/<page path>.md): <description>` (the colon and description left out when a page has none). Every page of the docs collection appears exactly once, and no line names a page that does not exist. After those groups come the plugin's own `## Documentation Sets` (the small and full files and one line per set of AC-4), `## Notes` and `## Optional` (*Plugin options*) sections.
- **AC-3** (`llms-full.txt`): opens with the plugin's line `<SYSTEM>This is the full developer documentation for Orvano</SYSTEM>`, then holds every page of the docs collection (drafts excluded, none today), each as its segment (AC-6), joined by a blank line, in the plugin's order (page ids sorted with `Intl.Collator("en")`, the overview page `docs` first through the default `promote`; not the sidebar order, which only `llms.txt` follows). The file ends right after the last segment, with no final newline. It holds no `import` line outside a code block, no `<Sample`, `<Starter` or `<ErrorList` text, no heading anchor link text ("Section titled") and no HTML comment.
- **AC-4** (sets): one custom set per sidebar group (*Plugin options*), labelled with the group's label, holding exactly that group's pages, served at `/_llms-txt/<slug>.txt` where `<slug>` is the plugin's GitHub slug of the label (`start-here`, `database`, `storage`, `realtime`, `functions`, `sites`, `webhooks`, `cli`, `concepts`, `api`, `sdks`). Each set's description is `The <label> pages of the Orvano docs.` A set opens with `<SYSTEM><label>: <description></SYSTEM>` and is minified like `llms-small.txt` (the plugin builds sets with `minify: true` and without `exclude`), so the excluded pages of AC-5 stay in their sets and a set is not a verbatim slice of `llms-full.txt`; the tests check a set by its page headings, never by parity.
- **AC-5** (`llms-small.txt`): opens with `<SYSTEM>This is the abridged developer documentation for Orvano</SYSTEM>` and holds every page of `llms-full.txt` except the pages on the *Small exclusions* list, minified by the plugin's defaults (note and tip asides and `<details>` removed, prose whitespace collapsed, code blocks kept whole). The test checks it by headings: for every page not excluded the line `# <title>` followed by a blank line is present, and for every excluded page it is absent. Its size in bytes is at most 80 percent of `llms-full.txt`'s (72 percent when this spec was built: 733,738 of 1,023,445 bytes), so it stays meaningfully smaller as the docs grow. The *Index preamble* names the excluded pages, so an agent knows where they are.

*Pages as Markdown*

- **AC-6** (one renderer): `website/src/pages/[...slug].md.ts` prerenders, for every page of the docs collection (drafts excluded), the file `dist/<id>.md` (`docs/start/mcp` gives `/docs/start/mcp.md`, the overview page `docs` gives `/docs.md`, `docs/realtime` gives `/docs/realtime.md`). Its body is the page's segment exactly as `llms-full.txt` builds it: `# <hero title or title>`, a blank line, `> <hero tagline or description>` and a blank line when there is one, then the result of the plugin's own `entryToSimpleMarkdown(entry, context, false)`, imported by the relative path `../../node_modules/starlight-llms-txt/entryToSimpleMarkdown.ts` (the package's `exports` holds only `.`, so a bare specifier fails; `astro check` type checks the import). The title and blockquote rule repeats the plugin's `generator.ts` (no page uses `hero` today); AC-8 is the guard if a plugin upgrade changes it. It adds nothing and rewrites nothing, so a page's Markdown is a verbatim slice of `llms-full.txt`. Unlike the segment, the file ends with one newline.
- **AC-7** (served as Markdown): `astro preview` answers every `.md` page with `200` and `Content-Type: text/markdown`, and each `llms*.txt` file with `text/plain`. So do the set files under `/_llms-txt/`. Every built HTML page of the docs collection (`/docs/` and below; not the 404 page) carries `<link rel="alternate" type="text/markdown" href="/<id>.md">` in its head, added by a Starlight route middleware (`src/routeData.ts`, `defineRouteMiddleware`, registered as `routeMiddleware`) that pushes the tag onto `starlightRoute.head` when the route has a docs entry whose id is `docs` or starts with `docs/`.
- **AC-8** (parity): a Playwright test reads every `.md` page and fails when any page's text, its one final newline removed, is not found verbatim in `llms-full.txt`, when a page's file opens with anything but `# <title>`, or when the set of `.md` pages differs from the set of page ids. A page id is the file path under `src/content/docs/` without its extension and without a final `/index` (`docs/index.mdx` is `docs`, `docs/realtime/index.mdx` is `docs/realtime`, `docs/cli/commands/index.md` is `docs/cli/commands`); the 404 page is not a page. Pages are never counted by splitting on `# `, since code blocks hold `#` comment lines.

*Samples and snippets an agent copies*

- **AC-9** (samples reach the Markdown intact): for every `<Sample file="...">` and `<Starter runtime="..." file="...">` on a page (found with the tag rule `check-samples.mjs` uses: one line, `file` a plain string), the Playwright test of AC-8 finds the file's text, trimmed as the component trims it (`Sample.astro` removes one trailing newline, `Starter.astro` all trailing whitespace), verbatim between a fence line tagged with the component's language for that file ending (`ts`, `tsx`, `dart`, `csharp`, `xml` for `.csproj`, `json`, `js`, `yaml`) and the fence's closing line, in that page's `.md`. The match is exact: a sample that fails is fixed in the plugin options or the page, never by loosening the test. A `<Sample>` or `<Starter>` stands on its own line at the top level of a page, never inside a list item or an aside, where the Markdown would indent or quote the fence. These are the files CI already compiles (*Compiled today*), so the Markdown an agent reads is code that type checks.
- **AC-10** (inline JSON and YAML parse): `scripts/check-samples.mjs` (the `lint` step) parses every `json` fence with `JSON.parse` and every `yaml` fence with the `yaml` package (every document in it), after removing the opening fence's indent from each line (fences inside list items are indented), and reports `file:line json block does not parse: <reason>` (or `yaml`) for each failure. `jsonc`, `toml` and the other inline languages are not parsed (*Inline checks*).
- **AC-11** (inline requests name real operations): `check-samples.mjs` reads `../contract/openapi.json` and, for every `http` fence, every line that starts a request (`GET`, `POST`, `PUT`, `PATCH`, `DELETE` or `HEAD`, a space, then a path starting with `/v1/`) must match an operation of the contract: the same method, and a path whose segments equal the contract path's segments, a `{name}` segment matching any one segment. The query string and a trailing ` HTTP/1.1` are ignored, and a request segment holding `…` or `...` (`fil_…`) matches any one contract segment. A miss reports `file:line request "<METHOD> <path>" matches no operation in contract/openapi.json`. Paths outside `/v1/` (`/mcp`, `/fn/...`, `/oauth/...`, `/.well-known/...`) are not checked.
- **AC-12** (inline commands exist): a CLI test (`DocsCommandLineTests` in `cli/Orvano.Cli.Tests`) reads every `.md` and `.mdx` page under `website/src/content/docs/`, takes each `orvano` command in a `bash` or `sh` fence (*Command extraction*), parses it with the real command tree (`Cli.Build`), and fails naming the page, the line and the parse errors when any command has a parse error. It also fails when it finds fewer than 100 commands, so a broken extractor cannot pass by finding none.
- **AC-13** (fixtures): `scripts/check-samples.test.mjs` gains fixture cases for AC-10 and AC-11 (a good and a bad JSON block, a good and a bad YAML block, a request that matches, one with a wrong method, one with an unknown path, a templated segment, a query string, a non `/v1` path that is skipped), with a small fixture `contract/openapi.json` under the fixture root (the script reads `<root>/contract/openapi.json` when a root is given, as it reads `<root>/skills/`, and `../contract/openapi.json` beside `website/` otherwise). The CLI test has unit cases for the extractor (continuation lines, `&&`, pipes, `$(...)`, comments, quotes and empty quoted words, placeholders, an indented fence, a heredoc body, a command that is not `orvano`, line numbers). A page that the new checks flag is fixed in this feature, and so is a generator that writes a flagged line (`Orvano.SdkGen`'s command list writes each required query flag into the usage line, since the parser requires it).

*CI and the docs page*

- **AC-14** (CI paths): `.github/scripts/ci-changes.sh` turns on `dotnet` and `images` for a changed `.md` or `.mdx` file under `website/src/content/docs/` (the CLI test of AC-12 and the server's docs pack, spec 0069, both read them, and the image embeds them), keeping every job name unchanged. The `web` and `docs_e2e` jobs already run for every `website/` change and for `contract/` (AC-11's input).
- **AC-15** (the docs page): the page `docs/start/docs-for-agents.mdx` ("Docs for agents", in the Start here group right after "Skills") explains the three files, the sets, the `.md` address of every page, what CI checks and what it does not (*Inline checks*), and that a connected agent can also read the same pages from an Orvano server through MCP (`search_docs`, `get_doc`, spec 0069). It shows the compiled sample `samples/typescript/read-docs-as-markdown.ts`, which fetches `llms.txt`, takes the first link under the first `## ` heading (the preamble links to excluded pages come before it), fetches that page's Markdown and prints its title, with plain `fetch` (no SDK call is involved: these are static files of the docs site). CI compiles the sample but cannot run it until the site is live (feature 90). The page uses no component but `<Sample>` (the server's docs pack, spec 0069) and goes into `sidebar.mjs`.

## Decision

**Chosen option**: the `starlight-llms-txt` plugin for the three files and the sets, and a per page `.md` route that calls the plugin's own page renderer, with parity, sample, snippet and command checks in CI.

The plugin owns the rendering; we add only the index text, the sets, the per page route and the checks, so there is one Markdown renderer for everything an agent reads from the docs site.

**Implementation skills**: `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`) for the parity tests.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

**Data model sketch**: no database and no server change. The inputs are files:

| Input | Owner | Read by |
|---|---|---|
| `website/sidebar.mjs` (new): the sidebar array, moved out of `astro.config.mjs` unchanged | the docs site | `astro.config.mjs` (Starlight's `sidebar`), `llms.config.mjs` (index and sets), the Playwright test |
| `website/llms.config.mjs` (new): exports `site` (`https://orvano.dev`, which `astro.config.mjs` also uses as `site`), `smallExclusions`, `pageMatter(slug)` and `llmsOptions(sidebar)`, the plugin options built from the sidebar and each page's front matter | the docs site | `astro.config.mjs`, the Playwright test |
| Page front matter (`title`, `description`, `hero`) | each page | the plugin, the `.md` route, `llms.config.mjs` |
| `website/samples/**`, `runtimes/*/template/**` | samples, runtimes | the pages (`<Sample>`, `<Starter>`), the parity test |
| `contract/openapi.json` | the contract export | `check-samples.mjs` (AC-11) |
| The CLI command tree (`Cli.Build`) | `cli/Orvano.Cli` | `DocsCommandLineTests` (AC-12) |

**Plugin options** (built by `llms.config.mjs`):

- `projectName`: `Orvano`.
- `description`: the overview page's description (`docs/index.mdx` front matter).
- `details`: the *Index preamble*, then the page index of AC-2. The index is computed when the config loads: for each sidebar group, for each `{ slug }` item, the page file `src/content/docs/<slug>.mdx`, `<slug>/index.mdx` or the same with `.md`, whose front matter is read with the `yaml` package (`title`, `description`); a slug with no file, a page with no `title`, or a sidebar item that is not `{ slug }` throws at config load and so fails the build.
- `customSets`: one per sidebar group, `label` the group label, `paths` the group's slugs (exact ids, matched by the plugin with micromatch), `description` as AC-4.
- `exclude`: the *Small exclusions* ids (they affect `llms-small.txt` only).
- `optionalLinks`: `orvano.json schema` (`https://orvano.dev/schema/orvano.json`, "The JSON Schema every orvano.json names (config as code).").
- `customSelectors`: `{ all: [".sl-anchor-link"] }`, a guard against heading anchor links reaching the Markdown (plugin issue 205); AC-3 checks the outcome either way.
- `promote`, `demote`, `minify`, `pageSeparator`, `rawContent`: the plugin defaults (`rawContent: false`, which renders components; `true` would leave `<Sample>` tags unexpanded).

**Index preamble** (the start of `details`, plain text, Markdown):

> These are the Orvano docs as Markdown for AI agents. Every page is also served as Markdown: add `.md` to its path without the trailing slash (`https://orvano.dev/docs/start/mcp.md`). The code samples on the pages are files that CI compiles and type checks against the SDKs, and every `orvano` command and `/v1` request written in a page is checked against the CLI and the API contract. Example addresses use `https://orvano.example.com`; put your own server's address in its place. A connected agent can also search and read these pages on any Orvano server through MCP (`search_docs`, `get_doc`). The abridged file leaves out the generated reference lists and the console tours: <each excluded page as `[<title>](https://orvano.dev/<id>.md)`, comma separated>.

Titles and descriptions go into the index as written in front matter (one line each; none holds a bracket or a line break today).

**Small exclusions** (left out of `llms-small.txt` only; each stays in `llms-full.txt`, its set and its own `.md`):

| Page | Why |
|---|---|
| `docs/api/errors` | the generated error code list; every problem answer already carries its code, hint and `docs_url` |
| `docs/cli/commands` | the generated command list; `orvano <command> --help` answers the same |
| `docs/storage/console`, `docs/realtime/console`, `docs/functions/console`, `docs/start/ai-console` | tours of console screens, which an agent does not drive |

**Command extraction** (AC-12): in each `bash` or `sh` fence, join a line ending in `\` with the next; drop a `#` comment that starts a line or follows a space outside quotes; split the line into commands at `&&`, `||`, `;` and `|` outside quotes, and take the text inside each `$(...)` as a command too; a command whose first word (after any `VAR=value` words) is `orvano` is checked. Its words are split the shell way (single and double quotes, backslash escapes), a quoted empty word (`''`) is kept, words from a redirection (`>`, `>>`, `<`, `2>`, `2>&1`) on are dropped, and a placeholder word (`<name>`, one holding `$`, or one that is only `…` or `...`) is replaced by `x` so it parses as a value (a flag keeps its name: `--data=$F` becomes `--data=x`). A prompt marker `$ ` at the line start is removed first. A fence indented inside a list item counts like any other. The body of a heredoc (`<<EOF`, `<<'EOF'`, `<<-EOF` up to its terminator line) is skipped. Commands are parsed with response files off, as `Cli.RunAsync` parses them (`ResponseFileTokenReplacer = null`), so `--data @body.json` is a value.

**Compiled today** (unchanged by this spec, listed so the docs page can say it): `samples/typescript/` and `samples/next/` (`samples:check` in the `web` job's typecheck, strict TypeScript against the workspace SDK), `samples/dart/` (`dart analyze` in the `dart` job), `samples/flutter/` (`flutter analyze` in the `flutter` job), `samples/csharp/` (Native AOT publish in the `csharp-sdk` job), `samples/cli/` (parsed by the CLI tests), and the runtime starters (built and run by the executor tests).

**Inline checks** (what an inline fence gets): `json` and `yaml` parse (AC-10), `http` requests to `/v1/` match the contract (AC-11), `orvano` commands in `bash` and `sh` parse (AC-12). Not checked, by design: `jsonc` (comments and placeholders on purpose), `toml`, `dotenv`, `text`, `diff`, `xml` (two iOS and Android snippets), any command that is not `orvano`, request bodies and headers, and whether a command would succeed against a server.

**API surface**: static files of the docs site; no Orvano endpoint changes.

| Path | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/llms.txt` | GET | none | the index (AC-2), `text/plain` | none (public static file) | none |
| `/llms-full.txt` | GET | none | every page (AC-3) | none | none |
| `/llms-small.txt` | GET | none | the abridged set (AC-5) | none | none |
| `/_llms-txt/<set>.txt` | GET | the set slug | one sidebar group's pages (AC-4) | none | `404` for an unknown set (static host) |
| `/<page id>.md` | GET | the page path | the page's segment (AC-6), `text/markdown` | none | `404` for an unknown page (static host) |

**Value sourcing**:

| Action | Value produced or displayed | Source |
|---|---|---|
| `llms.txt` | the site address in every link | Astro `site` (`https://orvano.dev`) |
| `llms.txt` | the H1 and blockquote | `projectName`; the overview page's front matter `description` |
| `llms.txt` | each group, its order and its pages' order | `website/sidebar.mjs` |
| `llms.txt` | each page's title and description | the page's front matter, read by `llms.config.mjs` |
| `llms.txt` | each page's link | `site` + `/` + the sidebar slug + `.md` (the same id the route uses, since Starlight's ids are the sidebar slugs) |
| `llms.txt` | the set lines, the small and full links | the plugin, from `customSets` and `site` |
| `llms-small.txt` | which pages | the plugin's `exclude`, from *Small exclusions* in `llms.config.mjs` |
| a page `.md` | the path | the docs collection entry `id` |
| a page `.md` | the title and blockquote | `entry.data.hero?.title || entry.data.title`, `entry.data.hero?.tagline || entry.data.description`, the plugin's own rule |
| a page `.md` | the body | `entryToSimpleMarkdown(entry, context, false)` from `starlight-llms-txt/entryToSimpleMarkdown.ts` |
| the head link | the Markdown address | the route's docs entry `id` in the route middleware |
| AC-11 | the operations | `contract/openapi.json` `paths` and their methods |
| AC-12 | the command tree | `Cli.Build(host)` with a test host (no network) |

**Key invariants**:

- One renderer: a page's `.md` is a verbatim slice of `llms-full.txt` (AC-8). No code of ours turns HTML or MDX into Markdown.
- One page list: the sidebar module is the one list of groups and their pages, read by Starlight, the plugin's sets and the index; a page missing from the sidebar fails the parity count of AC-8 only if it is also missing from the collection, so the existing rule (every page gets a sidebar entry, `website/AGENTS.md`) stays the rule, and AC-2's "every page exactly once" check enforces it for the index.
- The plugin is pinned to one exact version; a bump is a deliberate change that runs the parity tests (AC-8, AC-9) and reads the plugin's changelog.
- The docs site build stays fully static: every route here is prerendered.

**Security model**: public, static, read only files built from the public docs; they hold nothing a page does not. No secret, token or instance address is read at build time (examples use `https://orvano.example.com`). The plugin runs only at build time.

**Configuration required**: none. Serving `.md` as `text/markdown; charset=utf-8` and `.txt` as `text/plain; charset=utf-8` on the live host is part of the docs deploy (spec [0103](../0103-cloudflare-deploys/index.md), AC-5).

**Critical test scenarios**:

- Happy path: build the site, fetch `/llms.txt`, follow every `.md` link it lists, each answers `200` and is a slice of `llms-full.txt`; verifies **AC-2**, **AC-6**, **AC-7**, **AC-8**.
- Sample fidelity: every sample and starter a page shows is found byte for byte in a correctly tagged fence of that page's `.md`; verifies **AC-9**.
- Small stays small: `llms-small.txt` has none of the excluded pages' titles as a page heading and is at most 80 percent of the full file; verifies **AC-5**.
- Broken snippet: a JSON block with a trailing comma, a `GET /v1/nope` request and an `orvano storage bukets list` command each fail CI with the file and line; verifies **AC-10**, **AC-11**, **AC-12**.
- No markup leaks: no `import` line, component tag, "Section titled" text or HTML comment in `llms-full.txt`; verifies **AC-3**.

## Build plan

Tracer Bullet: the thinnest end to end thread first (one plugin build, one page as Markdown, one test proving they match), then thicken.

1. The thread: pin `starlight-llms-txt@0.12.0`, register it with default options, add `src/pages/[...slug].md.ts`, and a first Playwright test that `/llms-full.txt` holds `/docs/start/mcp.md` verbatim; satisfies **AC-1**, **AC-6** (one page).
2. `sidebar.mjs` and `llms.config.mjs`: the index preamble and page index, the sets, the exclusions, the optional link, the anchor selector; satisfies **AC-2**, **AC-4**, **AC-5**.
3. The route middleware with the alternate link; satisfies **AC-7**.
4. The full Playwright suite (`tests/llms.spec.ts`): the index, every page's parity and count, the sets, the small file's exclusions and size, the leaks, the content types, every sample and starter; satisfies **AC-2** to **AC-9**.
5. `check-samples.mjs`: JSON and YAML parsing and the request check, with fixtures and `node:test` cases; fix any page they flag; satisfies **AC-10**, **AC-11**, **AC-13**.
6. `DocsCommandLineTests` with the extractor and its unit cases; fix any page it flags; satisfies **AC-12**, **AC-13**.
7. `ci-changes.sh` paths, inside its `.md`/`.mdx` block (which ends in `continue`, so the later `website/src/content/docs/*` cases never see a page today), checked by hand with `git diff --name-only | .github/scripts/ci-changes.sh`; satisfies **AC-14**.
8. The "Docs for agents" page, its sidebar entry and `samples/typescript/read-docs-as-markdown.ts`; run `DocsPackTests` (the server embeds every page) and the docs search golden set; satisfies **AC-15**.

## Consequences

**Positive**:

- Agents get the standard `llms.txt` entry point, whole docs in one fetch, and any page as Markdown, all from the build that makes the site.
- One renderer for the full file and the pages, and a test that proves samples arrive intact, so what an agent reads is what CI compiled.
- Inline commands and requests can no longer name a command or operation that does not exist, a class of doc rot that hits agents hardest because they copy without checking.

**Negative / tradeoffs**:

- The plugin carries one small pnpm patch (empty code lines, AC-1) until the fix lands upstream; a version bump has to carry it forward or drop it.
- The per page route imports a source file of the plugin that its package does not export, so the plugin stays on one exact version and each upgrade needs a look (the tests catch a break).
- `llms-full.txt` is about 1 MB (about 250,000 tokens) and `llms-small.txt` about 28 percent smaller; the small file is "without reference lists and console tours", not a summary.
- The sets are minified (the plugin builds them that way), so a set and `llms-full.txt` differ in whitespace and asides; only the page `.md` files are exact slices.
- The build gets a few seconds slower (every page renders twice more: once for the full file and once for its `.md`; the small file renders again).
- Links inside the Markdown stay site relative (`/docs/start/agent-tokens/`), as the plugin writes them; an agent resolves them against `https://orvano.dev` and can add `.md`.

**Neutral**:

- The sidebar moves into `website/sidebar.mjs`; editing a page's sidebar entry happens there from now on (`website/AGENTS.md` says so after `/sync`).
- The server's docs pack (spec 0069) keeps its own C# converter for MCP; the two serve different readers (an instance's agents through MCP, and anyone through the public site) and are not required to match.

## Follow-up

- [ ] The docs deploy (built by spec [0103](../0103-cloudflare-deploys/index.md), AC-5 and AC-6, which also checks it live after every deploy): serve `.md` as `text/markdown; charset=utf-8` and `.txt` as `text/plain; charset=utf-8` on the live host, and confirm `https://orvano.dev/llms.txt` after the first deploy. The first deploy on 2026-12-31 answered with no charset, because Cloudflare drops it. Rules in `_headers` set it now; this closes when the live site shows it.
- [x] A visible "View as Markdown" link on each page: spec 0099, AC-4.
- [ ] When `starlight-llms-txt` ships per page Markdown itself (its issue 28), drop the route's deep import in favour of it.
- [ ] Report the doubled empty code lines to `starlight-llms-txt` with the patch as the fix, and drop `patches/starlight-llms-txt@0.12.0.patch` once a release carries it.
