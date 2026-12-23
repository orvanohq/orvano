# orvano

The Orvano TypeScript SDK, for browsers, React Native, Node 22 and later, Bun, Deno and edge workers. It signs users in, keeps and refreshes their session, retries what is safe to retry, and throws one error class with a stable `code`. It needs nothing beyond `fetch`. Install it with `npm install orvano@next` until the first stable release (the `next` tag holds the newest prerelease). The full guide is [the TypeScript SDK page](https://orvano.dev/docs/sdks/typescript/).

## Quick start

```ts
import { createClient, isOrvanoError } from "orvano";

const client = createClient({
  url: "https://orvano.example.com",
  project: "prj_...",
});
client.session.onChange((event) => console.log(event.type));

try {
  await client.auth.signInWithPassword({ email, password });
  const { user } = await client.auth.getSession();
} catch (error) {
  if (isOrvanoError(error, "auth.invalid_credentials")) {
    // Show error.hint, or your own message.
  }
}
```

On your server, with a server key (it throws if it ever loads in a browser or a mobile app):

```ts
import { createAdminClient } from "orvano/server";

const admin = createAdminClient({
  url,
  project,
  apiKey: process.env.ORVANO_API_KEY!,
});
const user = await admin.user.create({ email: "ada@example.com" });
```

## Next.js

For a Next.js 16 App Router app, the session lives in two httpOnly cookies. Refresh them in `proxy.ts`, add the token route, wrap the app in the provider, and sign in in a Server Action:

```ts
// proxy.ts
import { orvanoProxy } from "orvano/next/proxy";
export const proxy = orvanoProxy;
export const config = {
  matcher: [
    "/((?!_next/static|_next/image|favicon\\.ico|.*\\.[A-Za-z0-9]+$).*)",
  ],
};

// app/api/orvano/[action]/route.ts
import { createRouteHandlers } from "orvano/next";
export const { GET, POST } = createRouteHandlers();

// A Server Action, or a Server Component for reads
import { createServerClient } from "orvano/next";
const orvano = await createServerClient();
await orvano.auth.signInWithPassword({ email, password }); // writes both cookies
const current = await orvano.session.get();
```

Wrap the root layout in `<OrvanoProvider>` from `orvano/next`, and use `useOrvano()` and `useSession()` from `orvano/next/client` in client components. `next` and `react` are optional peer dependencies. The guide is [the Next.js page](https://orvano.dev/docs/sdks/nextjs/); `examples/next` is a working app.

## Layout

| Path                      | What it is                                                                                                                                                                              |
| ------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `src/core/`               | Hand written. The seam (`Transport`, `ApiCall`, `Page<T>`, `walkPages`) and the core behind it: `createTransport`, the errors, the user session, `createClient` and `createAdminClient` |
| `src/generated/client/`   | Generated. The `client` operations, from `createClientServices`                                                                                                                         |
| `src/generated/server/`   | Generated. The `server` operations, which extend the client ones, from `createServerServices`                                                                                           |
| `src/next/`               | Hand written. The Next.js helpers: the server client, the proxy, the route handlers and the provider; `src/next/client/` holds the browser client and the hooks                         |
| `test/`                   | Hand written tests on the fixture output, through a fake transport                                                                                                                      |
| `test/core/`              | Hand written tests of the core on a fake `fetch`                                                                                                                                        |
| `test/next/`              | Hand written tests of the Next.js helpers on a fake `fetch` and fake cookie stores                                                                                                      |
| `test/integration/`       | Hand written tests against a real Orvano from the shared SDK test server                                                                                                                |
| `test/fixture/generated/` | Generated from the fixture contract in `tools/fixtures/sdk-contract/`                                                                                                                   |

`orvano` exports `createClient`, `createTransport`, the errors and the client services; `orvano/server` exports `createAdminClient` and the server services. In a `browser` or `react-native` bundle, `orvano/server` loads `src/server-browser.ts`, which throws.

Never edit a generated folder. Change the contract or a template, then run `dotnet run --project tools/Orvano.SdkGen -- generate` from the repo root (see [`tools/Orvano.SdkGen/README.md`](../../../tools/Orvano.SdkGen/README.md)).

```bash
pnpm --filter orvano typecheck
pnpm --filter orvano lint
pnpm --filter orvano test               # unit tests on a fake fetch, no server
pnpm --filter orvano build              # dist/, as npm will get it
pnpm --filter orvano test:dist          # packs the package and checks what npm would get (build first)
pnpm --filter orvano test:integration   # against a real Orvano from tools/Orvano.SdkTestServer
```

MIT licensed.
