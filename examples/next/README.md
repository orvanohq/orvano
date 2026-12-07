# Orvano and Next.js sample

A small Next.js app that signs in with Orvano in Server Actions, keeps the session in two httpOnly cookies, and reads data on the server and in the browser ([spec 0023](../../docs/specs/0023-nextjs-helpers/index.md)). The guide is at `/docs/sdks/nextjs/` on the docs site.

| File                               | What it shows                                                                        |
| ---------------------------------- | ------------------------------------------------------------------------------------ |
| `proxy.ts`                         | `orvanoProxy` refreshes the cookies before a page renders; the literal `matcher`     |
| `app/api/orvano/[action]/route.ts` | The token and sign-out routes the browser client calls                               |
| `app/layout.tsx`                   | `<OrvanoProvider>` around the app                                                    |
| `app/page.tsx`                     | A Server Component reading the session                                               |
| `app/sign-in/`                     | Password sign up and sign in, and a magic link send, as Server Actions               |
| `app/auth/confirm/`                | The magic link landing page: a button, so a mail scanner signs nobody in             |
| `app/account/`                     | The session read on the server and in the browser, sign out, and sign out everywhere |
| `app/about/page.tsx`               | A static page; the proxy still refreshes on it                                       |

## Run it

You need a running Orvano with a project and a web platform for your app's origin (for `next dev`, `http://localhost`).

1. Put your values in `examples/next/.env.local` (the committed `.env` holds placeholders):

   ```bash
   NEXT_PUBLIC_ORVANO_URL=http://localhost:8080
   NEXT_PUBLIC_ORVANO_PROJECT=prj_...
   ```

2. Start it:

   ```bash
   pnpm --filter @orvano/example-next dev
   ```

Chrome and Firefox keep `Secure` cookies on `http://localhost`; Safari needs `next dev --experimental-https`.

## Test it

The Playwright suite runs against the shared SDK test server (spec 0020). Start it from the repo root, then run the suite; its config builds and starts the app on port 3100 and opens it at `http://app.localhost:3100`:

```bash
dotnet run --project tools/Orvano.SdkTestServer
```

```bash
pnpm --filter @orvano/example-next exec playwright install chromium
```

```bash
pnpm --filter @orvano/example-next test:e2e
```

Without `.sdk-test-server.json` the suite skips; in CI it fails.
