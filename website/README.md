# Orvano docs site and landing page

The Orvano documentation at `/docs/` and the landing page at `/`, built with Astro Starlight and themed with the design tokens in `docs/design/design-system/`. The design is spec [0004](../docs/specs/0004-docs-site-skeleton/index.md); the landing page's is spec [0100](../docs/specs/0100-landing-page/index.md).

You can run it from the repo root:

```bash
pnpm --filter @orvano/website dev
pnpm --filter @orvano/website build      # writes the static site to website/dist
pnpm --filter @orvano/website lint       # tokens, raw colours, sample rules, ESLint
pnpm --filter @orvano/website typecheck  # Astro files and every sample
pnpm --filter @orvano/website test       # the check scripts' own tests
pnpm --filter @orvano/website test:e2e   # Playwright and axe (build first)
```

## Add a page

1. Create a `.md` or `.mdx` file under `src/content/docs/docs/`. Every docs address starts with `/docs/`, so `src/content/docs/docs/start/check-your-server.mdx` is served at `/docs/start/check-your-server/`.
2. Add its slug to the `sidebar` in `astro.config.mjs`.
3. Link between pages with a trailing slash: `/docs/start/check-your-server/`.

Write in plain words, to `you`, in sentence case, with no exclamation marks.

## Add a code sample

Program code never goes into a page. It lives in a real file that CI compiles, and the page shows that file, so a reader only ever copies code that compiled.

1. Put the file under `samples/<language>/`, for example `samples/typescript/check-health.ts`. TypeScript samples use only types Node can strip, so `node check-health.ts` runs them as shown.
2. Show it on a page:

   ```mdx
   import Sample from "@/components/Sample.astro";

   <Sample file="typescript/check-health.ts" />
   ```

   `file` must be a plain string. The block's title is the file's name unless you pass `title`.

3. Run `pnpm --filter @orvano/website typecheck`. A type error in a sample fails it, and so fails CI.

Inline fenced blocks are for things that are not program code: `bash`, `sh`, `json`, `jsonc`, `yaml`, `toml`, `dotenv`, `http`, `text` and `diff`. The lint fails on a block with no language or any other language, on `<Code>` used directly, on a `<Sample>` whose file is missing, and on a sample file no page shows.

A new sample language needs three things: its extension in the map in `src/components/Sample.astro`, its folder under `samples/` with a compile step in `typecheck`, and a decision in a spec.

## Change the landing page

The page is `src/pages/index.astro`, with its copy, styles and snippets in `src/landing/`. It uses the design tokens and nothing of Starlight's.

- Never type a command into it. `src/landing/snippets.ts` reads each one from the docs page that owns it, and the build fails when that page or heading moves.
- Say only what is true on `main`. `tests/landing.spec.ts` compares the page with the docs pages it rests on.
- After a change to the tagline or the tokens, run `pnpm --filter @orvano/website social-card` and commit `public/social-card.png`.
- End a line that comes before a link with `{" "}`: Astro drops the line break, and the space with it.

## Colours and tokens

`src/styles/tokens.css` is generated from `tokens.json`. Never edit it by hand: change `tokens.json`, then run `pnpm --filter @orvano/website tokens`. `src/styles/theme.css` maps Starlight's variables onto the tokens. No raw colour may appear in `src/` outside `tokens.css`; the lint fails on one. If a colour pair fails contrast, move the variable to the next stronger token in the same family.

Code block options (themes, frame colours) live in `ec.config.mjs`, never in `astro.config.mjs`, because `<Code>` refuses an Astro config that holds function options.
