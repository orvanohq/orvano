# 0105. Console address: why

## Context

An operator is about to run a production server with the API on an `api.` host and wants the console on a `console.` host. Orvano has one public address, `Api:PublicUrl` (spec 0024), and builds every link from it. The first app that ships with an address in it freezes that address, so the console has to be able to move without it.

Facts from the code that shape the design:

- `PublicUrl.Console(path)` and `PublicUrl.Origin` already separate console links from the rest, except for the unsubscribe page and the GitHub manifest.
- The session cookie is `__Host-` with no `Domain`, so it can never reach two hosts.
- `orvano server init` claims the server with `Host: localhost` from inside the Docker network.
- The CLI opens a browser only when the login link is on the server it was told to use.
- `/fn` answers with a function's own headers and body, on the console's origin today.

Appwrite solves the same wish with `_APP_DOMAIN`, `_APP_CONSOLE_DOMAIN` and `_APP_CONSOLE_URL`; both of its hosts serve everything.

## The interview, answered

| Question | Answer | Why |
|---|---|---|
| Names of the settings? | `ORVANO_CONSOLE_DOMAIN` and `ORVANO_CONSOLE_URL`, `Api:ConsoleUrl` | The same pair as `ORVANO_DOMAIN` and `ORVANO_PUBLIC_URL` |
| `/console` on the API host: served, redirected or off? | Redirected, for now and not for good (`302`) | Old links work, and there is one place to sign in. A permanent redirect would outlive a removed split |
| Does the console host answer the whole API? | No, only what the console needs | One origin less that serves tenant content, and nobody builds an app against an address that may go away |
| Which address does the CLI's login link use? | The API address, which redirects | Changing the CLI's check would weaken it, and the released CLI would stop opening the browser |
| Which address does the unsubscribe page use? | The API address | End users see it, and emails are kept for years |
| Can the console host be another port of the same name? | No | Cookies ignore ports |
| Ask for the console domain in the installer? | No, a flag only | Most servers have one address; a question everybody must skip is noise |
| A new setup check ID? | No, the two checks cover both hosts | A new ID changes the contract and the console for one more line |

## Options considered

### What the two hosts serve

1. **Each host serves its own part** (chosen). One place to sign in, separate origins, and an address used wrongly says so at once. Costs one stage and a few marks.
2. **Both serve everything** (as Appwrite does). No new code beyond links. But two hosts then set two sessions, people do not know where to sign in, function answers share an origin with a console, and apps start to depend on the console host.
3. **The console host serves files only and calls the API host across origins.** The cookie would need `Domain` or `SameSite=None`, and credentials through CORS. Weaker, and against `HostOnlyCookieTests`.

### Where to decide

1. **In orvano, by the `Host` header** (chosen). Works behind any proxy, and it is tested with the rest.
2. **In the Caddyfile, by path.** Missing behind Coolify, Dokploy or any other proxy, and the list of paths would live apart from the routes.

### How a route says where it belongs

1. **By its surface, refused by default, with three marks** (chosen).
2. **A mark on every endpoint.** Hundreds of edits that repeat the surface.
3. **A list of paths.** Drifts from the routes.

### The API host's console

1. **A temporary redirect** (chosen).
2. **Off (`404`).** Breaks bookmarks and links in emails already sent.
3. **Keep serving it.** Two places to sign in, and the console stays on the origin of function answers.

## Rationale

Option 1 of each group gives people one place to sign in and apps one address that never moves, with the same cookie and the same checks as before. The rule for links follows from how long a link lives: what is stored outside Orvano keeps the address that cannot change. Because the default is refusal, the next route somebody adds is safe without knowing this spec.

## References

None.
