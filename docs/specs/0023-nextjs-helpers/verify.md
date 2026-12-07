# Verify: Next.js helpers · spec 0023 · updated 2026-12-06

_Steps derived from spec 0023 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones. The helpers are a library, so the real app here is the sample in `examples/next` running against a real Orvano._

Set up once: start the shared SDK test server from the repo root (`dotnet run --project tools/Orvano.SdkTestServer`, which needs Docker and writes `.sdk-test-server.json` with the Orvano address, a project with the web platform `http://app.localhost`, and Mailpit), then run `pnpm install`. For the hand checks, build and start the sample with the file's values: `NEXT_PUBLIC_ORVANO_URL=<url> NEXT_PUBLIC_ORVANO_PROJECT=<project> pnpm --filter @orvano/example-next build`, then the same variables with `start -H 127.0.0.1 -p 3100`, and open `http://app.localhost:3100` in Chromium.

## Commands

- [x] `pnpm --filter orvano typecheck && pnpm --filter orvano lint && pnpm --filter orvano test` → all pass, including `test/next/` → AC-1 to AC-17
- [x] `pnpm --filter orvano build && pnpm --filter orvano test:dist` → passes: `./next`, `./next/proxy` and `./next/client` point at `dist/next/` with types, `next` and `react` are optional peers, there are no `dependencies`, the built client modules start with `"use client"`, `dist/next/server.js` and `dist/next/proxy.js` import in Node, and a Next.js consumer of all three entries type checks → AC-16
- [x] Add `import { cookies } from "next/headers";` to a file under `src/next/`, `import { useState } from "react";` to one under `src/core/`, and `import { serverConfig } from "../config.ts";` to one under `src/next/client/` → `pnpm --filter orvano lint` fails on each; remove them → AC-17
- [x] `pnpm --filter @orvano/example-next lint && pnpm --filter @orvano/example-next typecheck && pnpm --filter @orvano/example-next build` with no `.env.local` → builds on the committed placeholders; `/about` and `/sign-in` are static (`○`) → AC-12, AC-18
- [x] In the sample, sign up on `/sign-in` → lands on `/account` with the email under "On the server"; the browser's cookies hold `__Host-orvano_access` and `__Host-orvano_refresh`, both `HttpOnly`, `Secure`, `SameSite=Lax`, `Path=/`, host only; `document.cookie` in the console holds neither → AC-2, AC-3, AC-4
- [x] On `/account`, "useSession: signed in as …" shows, and "Read the session in the browser" shows the email; the network panel shows `POST /api/orvano/token` answering `access_token`, `expires_in`, `user` and `session` and no refresh token, then a call to Orvano with `Authorization: Bearer` → AC-9, AC-13, AC-15
- [x] Search the page source of `/account` and every RSC answer for the refresh cookie's value → not found → AC-2, AC-4
- [x] Delete the access cookie and reload `/about` → the response has `Set-Cookie` for both cookies, `Cache-Control: private, no-store`, and a new refresh cookie value; `/` still says "Signed in as …" → AC-7
- [x] With the access cookie deleted, press "Sign out" on `/account` → both cookies are gone and you land on `/sign-in`; `/account` then redirects to `/sign-in` → AC-5, AC-10, AC-15
- [x] Sign in with a wrong password → the form shows Orvano's error detail and stays on `/sign-in` → AC-4, AC-18
- [x] Send a magic link from `/sign-in` → Mailpit holds an email linking to `http://app.localhost:3100/auth/confirm?orvano_token=…&orvano_action=magic_link`; opening it signs nobody in; pressing "Sign in" lands on `/account` → AC-6, AC-18
- [x] Sign in as the same user in a second browser, then "Sign out everywhere" in the first → it lands on `/`, signed out; the second browser's next load of `/account` redirects to `/sign-in` → AC-5, AC-10
- [x] `curl -i -X POST http://127.0.0.1:3100/api/orvano/token -H 'Sec-Fetch-Site: cross-site'` → `403` `sdk.cross_site_request` with `Cache-Control: no-store`; `GET /api/orvano/token` → `405` with `Allow: POST`; `POST /api/orvano/other` → `404` → AC-11
- [x] `pnpm --filter @orvano/example-next exec playwright install chromium && pnpm --filter @orvano/example-next test:e2e` → every test passes, axe included; without `.sdk-test-server.json` it skips, and with `CI=1` it fails → AC-19
- [x] `pnpm --filter @orvano/website lint && pnpm --filter @orvano/website typecheck && pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e` → `/docs/sdks/nextjs/` builds, sits in the SDKs sidebar between TypeScript SDK and Dart SDK, passes axe in both themes, and every `website/samples/next/` file compiles → AC-20
- [x] The design spec's SDK table, specs 0016, 0019 and 0021, and the SDK README each carry the spec 0023 change → AC-20
- [x] `printf 'examples/next/app/page.tsx\n' | .github/scripts/ci-changes.sh` → `web=true` and `sdk_integration=true`; the `sdk-integration` job in `ci.yml` installs Chromium and runs the sample suite → AC-19

## Value sourcing

- [x] The Orvano URL on the server is `url`, else `ORVANO_URL`, else `NEXT_PUBLIC_ORVANO_URL`; in the browser it is the provider's `url`, else `NEXT_PUBLIC_ORVANO_URL`, never `ORVANO_URL` → `config.ts`
- [x] The access cookie's `Max-Age` is the answer's `expires_in`; the refresh cookie's is whole seconds until `session.expires_at` → the token body
- [x] Whether to refresh is the access token's `exp` claim against now with a 60 second margin → the cookie
- [x] The `User-Agent` sent to Orvano is the incoming request's, cut to 512 characters → the request headers
- [x] The browser token's local expiry is now plus `expires_in` from the token route → the route's answer
