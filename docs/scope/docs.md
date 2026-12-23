# Scope: Docs

The docs site in `website/`, the machine readable outputs for agents, and the landing page. Every feature adds its own docs page as it ships; these features build the site around those pages. Part of the [Orvano scope](index.md).

## M0 (Phase 1: Foundation)

### 6. Docs site skeleton · done
A thin docs site that builds in CI, so every later feature has a place to put its page.
**Done when:** `website/` builds a static docs site in CI, themed with the design tokens, with a home page and one sample page whose code sample is compiled by CI.
Spec [0004](../specs/0004-docs-site-skeleton/index.md) · code in `website/`, `.github/workflows/ci.yml`
- [x] Design it (spec): `/architect docs site skeleton`
- [x] Build it: `/develop docs site skeleton`
  - [x] The thread: `/docs/` layout and root redirect, the TypeScript sample compiled in `typecheck`, `<Sample>` and the sample page (AC-1, AC-7, AC-8, AC-9)
  - [x] Guards: the sample rules, generated tokens and the colour check in `lint`, with `node:test` suites (AC-2, AC-10, AC-14)
  - [x] Theme: fonts, the token mapping, site title, favicon, code blocks in `ec.config.mjs`, and the home page (AC-3, AC-4, AC-5, AC-6, AC-11)
  - [x] Playwright and axe tests, the `docs-e2e` job and the `web` job's test step, the README (AC-12, AC-13)
- [x] Verify it: `/check verify docs site skeleton`

## M9 (Phase 3: Launch)

### 90. Docs site complete · in-progress
The full public docs: structure, search and a generated API reference.
**Done when:** the docs cover every v1 feature in a clear structure; search works; the API reference is generated from the contract; the site is live at `orvano.dev/docs`.
Spec [0099](../specs/0099-docs-site-complete/index.md) · code in `website/`, `tools/Orvano.SdkGen/Reference/`
- [x] Design it (spec): `/architect docs site complete`
- [x] Build it: `/develop docs site complete`
  - [x] The API reference and event list generated from the contract, compared in CI (AC-5 to AC-12)
  - [x] Structure: the sidebar groups, folded reference groups and the "View as Markdown" link (AC-1 to AC-4)
  - [x] Search and link tests, inside the docs and from the code that links to them (AC-13 to AC-15, AC-24, AC-25)
  - [x] Content: every wrong, stale and thin page, first app, settings, and lists compared with the code (AC-16 to AC-23)
- [x] Verify it: `/check verify docs site complete`
- [ ] Live at `orvano.dev/docs`: left open on purpose. No workflow deploys `website/` yet, because it needs a Cloudflare token only the maintainer can create, so the deploy is its own later piece

### 91. Machine readable docs · done
Docs an agent can read whole and trust.
**Done when:** `llms.txt`, `llms-full.txt` and `llms-small.txt` are generated on each docs deploy; every page is also served as Markdown; code samples are compiled and type checked in CI.
Spec [0085](../specs/0085-machine-readable-docs/index.md) · code in `website/`, `cli/Orvano.Cli.Tests/`, `.github/scripts/ci-changes.sh`
- [x] Design it (spec): `/architect machine readable docs`
- [x] Build it: `/develop machine readable docs`
  - [x] The thread: the plugin, the per page `.md` route through its renderer, the sidebar module and the `llms.txt` index, sets and small exclusions, the head link (AC-1 to AC-7)
  - [x] Parity: the Playwright suite for the files, every page and every sample and starter (AC-2 to AC-9)
  - [x] Inline checks: JSON, YAML and `/v1` requests in `check-samples.mjs`, `orvano` commands in the CLI tests, fixtures, page and generator fixes (AC-10 to AC-13)
  - [x] CI paths and the "Docs for agents" page with its sample (AC-14, AC-15)
- [x] Verify it: `/check verify machine readable docs`

### 92. Landing page · done
The front door for the public beta, on the same static site as the docs.
**Done when:** `orvano.dev` shows one landing page that says what Orvano is, how to install it and how to connect an agent, in the design system's look.
Spec [0100](../specs/0100-landing-page/index.md) · code in `website/src/pages/index.astro`, `website/src/landing/`
- [x] Design it (spec): `/architect landing page`
- [x] Build it: `/develop landing page`
  - [x] The thread: the page at `/` with the install command read from the docs page, and its drift test (AC-1, AC-3, AC-6, AC-7)
  - [x] The services, the example session, the agent section, themes and copy buttons (AC-2, AC-4, AC-5, AC-9, AC-10, AC-13)
  - [x] Metadata and the social preview (AC-14)
  - [x] Access, phone, links and weight tests, with the machine readable docs unchanged (AC-8, AC-11, AC-12, AC-13, AC-15)
- [x] Verify it: `/check verify landing page`

## Deferred
- **Full marketing site**: features, comparison and changelog pages
