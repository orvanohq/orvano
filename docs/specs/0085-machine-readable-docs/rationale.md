# 0085. Machine readable docs: rationale

## Context

Orvano is built for AI coding agents, and agents read docs differently from people. They fetch a well known index (`llms.txt`, a convention a growing number of tools look for), load whole documentation sets into their context, and copy code without checking it. The docs site (`website/`, Astro Starlight, spec 0004) serves only HTML today: an agent gets navigation, scripts and Expressive Code markup around the content, and has no single file to load.

`docs/design/spec.md` already settles the shape: `orvano.dev/llms.txt`, `llms-full.txt` and `llms-small.txt` from the `starlight-llms-txt` plugin on each docs deploy, and every page also served as Markdown (`/docs/auth/oauth.md`). The scope (`docs/scope/docs.md`, feature 91) adds that code samples are compiled and type checked in CI.

Most of the samples rule already holds. Since spec 0004 every program a page shows is a file under `website/samples/` that CI compiles (TypeScript and Next.js in the `web` job, Dart, Flutter and C# in their jobs, CLI files in the CLI tests, runtime starters in the executor tests), and `check-samples.mjs` refuses program code typed into a page. What is not checked is everything typed inline: 249 `bash` blocks full of `orvano` commands, 52 `json` and 8 `yaml` blocks, and 25 `http` blocks with `/v1` request lines. A renamed command or a moved route leaves these quietly wrong, and an agent copies them as readily as a sample. A second gap opens with this feature: the Markdown an agent reads is produced by rendering, so nothing yet proves the sample in the Markdown is the file CI compiled.

The site is not deployed yet (feature 90 makes it live), so "on each deploy" here means "on each build": the deploy ships what the build writes. The Orvano server already embeds the docs and converts them to Markdown for its MCP tools (spec 0069, `MdxConverter` in C#), for agents connected to an instance; the public site needs its own output for everyone else.

## Options considered

### Option 1: `starlight-llms-txt` for the three files, a per page route calling the plugin's own renderer (chosen)

Add the plugin (0.12.0, peers `astro ^7` and `@astrojs/starlight >=0.41`, matching the site's Astro 7.3 and Starlight 0.43) for the three files and the sets, feeding it an index built from the sidebar. The plugin renders each page through Astro's container API, so components like `<Sample>` produce their real output, and turns the HTML back into Markdown with special handling for Expressive Code blocks. A prerendered `[...slug].md.ts` route calls the same function, `entryToSimpleMarkdown`, by importing the plugin's installed source file.

**Pros**:
- One renderer for the full file and every page: a page's Markdown is provably a slice of the full file.
- No conversion code of ours to maintain; the plugin already handles code blocks, asides, tabs and comments.
- Components render for real, so the error list page carries the full generated list, not a placeholder.
- The prototype built cleanly (86 pages, `astro check` clean, `.md` served as `text/markdown` by `astro preview`).

**Cons**:
- The route imports a file the package does not export, so the plugin is pinned to an exact version and an upgrade may need the import adjusted.
- The plugin's default `llms.txt` lists no pages; the page index has to be built by us and passed as `details`.

### Option 2: the plugin for the three files, and a per page converter of our own from the MDX source

Write a JavaScript twin of the server's `MdxConverter` (spec 0069 rules: strip front matter and imports, expand `<Sample>` and `<Starter>` to fences from the files, rewrite links) and run it in a route.

**Pros**:
- Samples land byte for byte by construction, with no HTML round trip.
- Links could be rewritten to `.md` addresses.

**Cons**:
- Two renderers on the public site (the plugin's for the full file, ours for pages) that will drift; a page and its slice of `llms-full.txt` could disagree.
- A third copy of the conversion rules beside the C# one, and every new component taught to it by hand.
- The error list page would become a pointer instead of the list.

### Option 3: a companion plugin for per page Markdown (`starlight-dot-md` and similar)

Use an existing add on that serves each page at `.md`.

**Pros**:
- No route of our own.

**Cons**:
- The candidates found serve the raw MDX source, so a page's Markdown would hold `import` lines and unexpanded `<Sample file="...">` tags instead of the code, which is the content an agent needs most.
- Another dependency with its own Astro 7 compatibility to track, for a twenty line route.

### Option 4: build all three files and the pages ourselves, no plugin

**Pros**:
- Full control over the format, links and ordering.

**Cons**:
- Rebuilds what the plugin does well, against `docs/design/spec.md`, which names the plugin.
- All rendering edge cases (Expressive Code, asides, diff blocks) become ours.

## Rationale

The force that matters most is trust: an agent should be able to load any of the outputs and get the same text, and the code in that text should be what CI compiled. Option 1 is the only one with a single renderer for everything the public site serves to agents, which turns "the page and the full file agree" into a one line parity test, and it lets a second test check every sample against the very bytes the compilers saw. The deep import is the price; an exact pin, an `astro check` that type checks the import, and the parity tests make a breaking upgrade loud rather than silent, and the plugin's open issue for per page Markdown (issue 28) is the way out when it lands.

Option 2 looks safer for samples but trades one risk for a worse one: two renderers on the same site disagree eventually, and an agent cannot tell which to believe. Option 3 fails the core need (it shows `<Sample file="...">` instead of the code). Option 4 contradicts a settled design choice for no gain.

The inline checks follow the same reasoning at lower cost. Parsing JSON and YAML and matching `/v1` request lines against the committed contract are cheap static checks in the existing `lint` step. Checking `orvano` commands against the real System.CommandLine tree belongs in the CLI tests, which already build that tree without a network and already run whenever docs pages change once AC-14 fixes the CI paths. Running commands against a live server was rejected: it needs a seeded instance per page and would make docs edits slow and flaky, while a parse check already catches the common rot (renamed commands, removed flags).

`llms-small.txt` drops whole pages rather than parts of pages because the plugin's minifier only removes asides, `<details>` and whitespace, and code samples are the part an agent most needs. Leaving out the two generated reference lists (each fully answered elsewhere: problem answers carry their code and hint, and `--help` lists commands) and the four console tours keeps every how to page and every sample while making the file about a quarter smaller; the 80 percent cap keeps that true as the docs grow.

## References

**Project sources**:
- `docs/design/spec.md`, the Docs row and the AI native docs section (the plugin, the three files, `.md` per page)
- `docs/scope/docs.md`, feature 91
- Spec 0004 (docs site skeleton: samples, `check-samples.mjs`), spec 0069 (the server's docs pack and `MdxConverter`), spec 0070 (the CLI command tree and generated command list), spec 0007 (the contract)
- `website/AGENTS.md`

**Practices and standards**:
- The `llms.txt` convention (an H1, a blockquote summary, then sections of Markdown links)
- Docs as tests: every snippet a reader may copy is checked by CI

**Links** (checked 2026-12-14):
- starlight-llms-txt on npm (0.12.0, 2026-09-15): https://www.npmjs.com/package/starlight-llms-txt
- starlight-llms-txt configuration: https://delucis.github.io/starlight-llms-txt/configuration/
- Per page Markdown feature request (issue 28) and heading anchor leak (issue 205): https://github.com/delucis/starlight-llms-txt/issues
