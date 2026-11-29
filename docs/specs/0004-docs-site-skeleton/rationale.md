# 0004. Docs site skeleton: reasoning

The build spec is [index.md](index.md). This file holds the why. `/develop` does not need it.

## Context

Feature 6 asks for a thin docs site that builds in CI, is themed with the design tokens, and has a home page and one sample page whose code sample CI compiles. The site already exists as a bare Starlight scaffold from spec 0001.

Three things were open, and each one outlives the skeleton:

- **The sample pattern.** The project rule is that every service feature ships a docs page with a sample that CI compiles. About 90 features will copy whatever the first page does. Agents read these docs and copy the code, so a stale sample is a product bug, not a typo. No SDK exists yet, so the first sample cannot call one.
- **The address of a page.** The design spec serves docs at `orvano.dev/docs` and later puts a landing page at `orvano.dev` on the same static site. From feature 8 on, every API error carries a `docs_url`. An address chosen now and moved later breaks links that live inside shipped servers.
- **The theme.** The design system's own `tokens.css` goes dark whenever the OS is dark. Starlight has a reader facing switch that writes `data-theme` on `<html>`. Loaded as is, a reader on a dark OS who picks Light would still get dark tokens. The token pairs are checked for contrast, but mapping them onto Starlight's own variables is new work that can break contrast again.

The project is at the Alpha tier, built Tracer Bullet, by a small team. Anything added here is something that team keeps running.

## Options considered

### Option 1: Sample files shown by a `<Sample>` component

Each sample is a real file under `website/samples/<language>/`. The website `typecheck` compiles the TypeScript ones. A small component finds the file, picks the language from its extension and renders it. A lint script blocks program code typed straight into a page.

**Pros**:
- The page shows the file CI compiled, so the two cannot drift.
- Works for any language. Dart and C# add a folder and a compile command, the pages do not change.
- Uses only tools already in the repo (`tsc`, Starlight's `<Code>`).
- Samples are runnable as they stand.

**Cons**:
- A custom component and a check script to own.
- The author edits two files for one page.
- A page shows whole files only, unless regions are added later.

### Option 2: Inline code checked by Twoslash

Code stays in the page. The `expressive-code-twoslash` plugin runs the TypeScript compiler over each block at build time and adds hover types.

**Pros**:
- One file per page, and the reader gets hover types.
- No custom component.

**Cons**:
- TypeScript only. Dart and C# samples would need a second, different mechanism.
- A new plugin in the build path of every page, tied to the Expressive Code and TypeScript versions.
- A block is not a runnable file, so "run this" needs copy and paste into a file first.

### Option 3: Inline code extracted by a script

Code stays in the page. A script pulls fenced blocks out into temp files and compiles them.

**Pros**:
- One file per page, and it can cover any language.

**Cons**:
- You own an extractor, and compile errors point at temp files, so you also own line mapping back to the page.
- Blocks that need shared setup (imports, a client) need a convention for hidden lines, which is a small language of its own.

## Rationale

**Samples as files.** The force that decides this is the number of languages. Orvano ships TypeScript and Dart SDKs and a C# server. Only a file on disk can be handed to every compiler without translation, so Option 1 is the only one that does not need a second mechanism within a few milestones. Its cost, one component and one script, is small and paid once. Twoslash is the better reading experience for a TypeScript only project, which this is not. Extraction rebuilds what the file system already gives for free.

**TypeScript first, calling `/healthz`.** The site's toolchain already type checks TypeScript, and the first SDK is TypeScript, so no CI tooling is added. `/healthz` is the only public behaviour that exists today (spec 0002), so the sample is true now and stays true.

**Compile only, inside `typecheck`.** Running samples needs a live server in the web job. That is a real cost for one sample and belongs with feature 91. Putting the compile inside `typecheck` means it runs the same way on a laptop and in CI with no workflow change.

**An allow list for inline blocks.** The rule the engineer chose is "program code must be a compiled sample". A block list of program languages fails open when a new language appears. An allow list fails closed, and adding a language to it is a one line, reviewed change.

**Docs under `/docs/`, root kept free.** Setting Astro's `base` to `/docs` would also give the right addresses, but it puts the whole project under `/docs`, so the landing page could not live in the same site as the design spec asks. Placing the content one folder down gives the same addresses and leaves `/` free. Staying at the root for now was rejected because `docs_url` values start shipping in feature 8.

**A generated token file.** Importing the design system's `tokens.css` as is would break the Light choice on a dark OS. The console met the same problem and solved it with a generated file and a drift check (spec 0003), so the docs site copies that pattern rather than inventing another. Sharing one generator was set aside because it reworks a console file that is already verified, for a saving of about fifty lines.

**Fontsource, not Google Fonts.** The console already hosts the fonts itself, and a docs page that calls a third party on every load is a privacy and reliability cost with no gain.

**Starlight reading sizes.** The token type scale is tuned for a dense dashboard. Docs are long reads, and Starlight's sizes are tuned for that. Fonts, weights and colours still come from the tokens, so the two still read as one product.

**Stock syntax themes on a token frame.** The tokens have no syntax palette, and the design system says not to invent hues. A maintained theme pair with automatic contrast correction is safer than a hand made palette, and the frame around it still comes from the tokens.

**axe in CI, in its own job.** The theme mapping is where contrast can break, and every later page inherits it, so it is checked once by a machine rather than once by eye. A separate job keeps a docs failure easy to tell from a console failure.

**Dark when JavaScript is off** (revised 2026-11-28, during the build). The first version of AC-4 said the site follows the OS with JavaScript off, through a `:root:not([data-theme])` rule. The build showed that rule can never apply: Starlight's page template writes `data-theme="dark"` into every built page, and Expressive Code picks each code block's colours from that same attribute. Making the site follow the OS without JavaScript would mean a build hook that strips the attribute from every page, plus switching Expressive Code to its media query mode. That rewrites Starlight's output and changes how code block themes are chosen, two places a Starlight upgrade can break silently, the same fragility already listed under Consequences. A `<noscript>` stylesheet was also weighed; it can swap the page tokens but not the code blocks, so it leaves dark code on a light page. Readers with JavaScript off are a small group, and the dark theme passes the same AA scan, so they still get a readable page. Accepting Starlight's default costs nothing to build or keep. If readers ask for it, the build hook is the path to revisit.

**The home page stays plain.** The landing page is feature 92. A hero here would overlap it and most of its cards would link nowhere yet.
