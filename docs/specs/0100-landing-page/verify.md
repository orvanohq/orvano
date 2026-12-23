# Verify: landing page · spec 0100

These steps prove the page on the built docs site. Build it first (`pnpm --filter @orvano/website build`), then serve it (`pnpm --filter @orvano/website preview`) or let Playwright do so. `L` below means `pnpm --filter @orvano/website test:e2e tests/landing.spec.ts`.

## The page

- [x] Open `/` → `200`, no redirect, one `h1`, then an `h2` each for services, install and agents, with the footer last; `/docs/` still opens the docs → AC-1 (`L`)
- [x] Read the hero and the services → the title, what an app gets, the example table named "Example", eight services each with one sentence and a docs link; the named words stand on those docs pages → AC-2, AC-5 (`L`)
- [x] Read the install section → the command, the server needs, the link to the install page, and beside the command the note that it does not work yet → AC-3, AC-5 (`L`)
- [x] Open each editor in the agents section → Claude Code, Cursor and VS Code show their setup, then what an agent cannot do alone and the other ways to connect → AC-4 (`L`)
- [x] Read the whole page for claims → pre alpha, no public beta, no customer, quote, other company's logo, benchmark, count of users or date → AC-5 (by eye, and `L` for the note)

## Commands stay true

- [x] Rename the `### Cursor` heading in `docs/start/mcp-oauth.mdx` and build → the build fails with `Landing page snippet from "Cursor" on docs/start/mcp-oauth: the page has no such heading.` Then put it back → AC-6
- [x] `pnpm --filter @orvano/website test` → the `docsFence` cases pass: a missing or repeated heading, a missing block, an unexpected start → AC-6
- [x] Change the install command in `dist/index.html` alone and run `L` → the two drift tests fail. Then build again → AC-7
- [x] Follow every link on the page that stays on the site → each page and `#` anchor exists → AC-8 (`L`)

## Look, access and weight

- [x] `pnpm --filter @orvano/website lint` → no raw colour; one `.button.primary` on the page → AC-9
- [x] Look at the page at 1280 and 375 wide in light and dark, and in forced colours → text, borders, the example's outcomes and the buttons stay readable → AC-9, AC-11 (by eye)
- [x] Choose Light on `/`, open `/docs/`, choose Dark there and go back → each page follows the other; the Back button shows the last choice in the page and the select; on Auto a change of the OS theme shows at once; with JavaScript off the page is dark → AC-10 (`L`)
- [x] axe in both themes at both sizes, the skip link, focus rings and target sizes → no violation → AC-11 (`L`)
- [x] Open the page at 320 wide with every editor open → it never scrolls sideways, and a long command wraps → AC-12 (`L`)
- [x] Load the page and list its requests → none to another origin, one script file (Astro's prefetch, 2.4 KB), HTML and CSS 28 KB, no image but the favicon → AC-13 (`L`)
- [x] Load it with JavaScript off → every word and command is there; no copy button and no theme choice → AC-13 (`L`)

## Machines

- [x] Read the head → title, description, canonical, Open Graph and Twitter tags; the preview is a 1200 by 630 PNG at an absolute address; the sitemap lists `https://orvano.dev/` → AC-14 (`L`)
- [x] Run `tests/llms.spec.ts` and compare the outputs with a build from before the change → it passes unchanged, and `llms.txt`, `llms-full.txt`, `llms-small.txt`, every set and every `.md` page are byte identical → AC-15

## Commands

```bash
pnpm --filter @orvano/website lint && pnpm --filter @orvano/website typecheck
pnpm --filter @orvano/website test
pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e
```

## Last run

2026-12-22, on a production build of this branch: the full Playwright and axe suite passed (183 tests, 41 of them for this page), and lint, typecheck and the unit tests passed. The two drift checks failed as they should, and the files were put back. After the fresh model review, changing the ports or a next step in the built page, or taking the Back fix out, failed the tests as it should. On a throttled phone (Playwright's Chromium) the largest paint came at 0.6 seconds with no visible layout shift, about 91 KB transferred with the fonts.

Not checked: the page on `orvano.dev`, since nothing deploys `website/` yet, and any browser but Chromium.

## Acceptance criteria coverage

- AC-1 to AC-5: the page · AC-6 to AC-8: commands stay true · AC-9 to AC-13: look, access and weight · AC-14, AC-15: machines
