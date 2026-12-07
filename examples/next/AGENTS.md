# Next.js sample

## Overview

`@orvano/example-next` (private workspace package): a small Next.js 16 App Router app that uses the `orvano/next` helpers ([spec 0023](../../docs/specs/0023-nextjs-helpers/index.md)). It signs in with Server Actions, keeps the session in two httpOnly cookies, and reads data on the server and in the browser. `README.md` maps its files. It is the real app `/check verify` runs for feature 25, and its Playwright suite is the end to end proof in CI.

## Commands

```bash
pnpm --filter @orvano/example-next dev         # needs .env.local with NEXT_PUBLIC_ORVANO_URL and NEXT_PUBLIC_ORVANO_PROJECT
pnpm --filter @orvano/example-next lint && pnpm --filter @orvano/example-next typecheck && pnpm --filter @orvano/example-next build
pnpm --filter @orvano/example-next exec playwright install chromium
pnpm --filter @orvano/example-next test:e2e    # start tools/Orvano.SdkTestServer first; builds and serves the app on port 3100
```

## Conventions

- The app imports the helpers by their public names (`orvano/next`, `orvano/next/proxy`, `orvano/next/client`), as an app outside the repo would; `next.config.ts` lists `orvano` in `transpilePackages` because the workspace package exports `.ts` sources.
- `.env` is committed with placeholders (a `.gitignore` exception), so `build` works with no `.env.local`; real values go in `.env.local`, never in `.env`.
- `proxy.ts` keeps its `config.matcher` a literal; Next reads it at build time.
- Sign in, sign up and sign out run only in Server Actions (`actions.ts` beside each page). The magic link page signs in only on a button press, so a mail scanner spends nothing.
- The Playwright suite opens the app at `http://app.localhost:3100`, the web platform origin the SDK test server registers. It skips without `.sdk-test-server.json` and fails in CI without it. Every page gets an axe scan.
- CI: `ci-changes.sh` maps `examples/*` to the `web` and `sdk_integration` jobs; the `sdk-integration` job installs Chromium and runs `test:e2e`. The `orvano` image copies this `package.json` into its install layer (`deploy/orvano.Dockerfile`).

## Related specs

- [0023 Next.js helpers](../../docs/specs/0023-nextjs-helpers/index.md)
- [0016 Sessions and tokens](../../docs/specs/0016-sessions-tokens/index.md): the cookie contract

_Drafted by /sync from the introducing change, worth a quick human pass._
