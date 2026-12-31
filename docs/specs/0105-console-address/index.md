# 0105. Console address: an optional host of its own for the console

**Date**: 2026-12-31
**Status**: In Progress

## Summary

Today one Orvano server has one public address, and everything lives on it: the API apps call, the console people sign in to, function answers and file links. This spec lets an operator give the console its own host, such as `console.example.com`, while the main address, such as `api.example.com`, stays what apps call. One new setting turns it on, on a new server or a running one, and removing it puts everything back. With the setting empty nothing changes. People sign in at one place, the console address. Everything that lives outside Orvano for a long time (apps, file links, emails to end users, AI clients, GitHub) keeps the API address, so it never breaks. The API contract and the database schema do not change.

## Requirements

**User stories**:
- As an operator, I want the console on its own host, added to a server that is already in use, so that the address my apps call never changes.
- As a member, I want one clear place to sign in, also when I follow an old link.
- As a developer, I want every address I copy from the console to be the one my app must call.

**Words**: the *API address* is `Api:PublicUrl`. The *console address* is `Api:ConsoleUrl`. Their host names are the *API host* and the *console host*. *Split* means a console address is set.

**Acceptance criteria**:

*The setting*
- **AC-1**: `Api:ConsoleUrl` (Compose `ORVANO_CONSOLE_URL`) is an optional origin with the same rules as `Api:PublicUrl` (`PublicUrl.TryNormalize`). In Compose, `ORVANO_CONSOLE_DOMAIN` gives it: `https://<ORVANO_CONSOLE_DOMAIN>`, unless `ORVANO_CONSOLE_URL` is set. Behind another proxy either one alone is enough. With the shipped Caddy `ORVANO_CONSOLE_DOMAIN` is the one to set, since Caddy reads only that.
- **AC-2**: Empty or not set means no split: every answer, link, header, redirect, check and log line is what it was. An upgrade that does not set it changes nothing.
- **AC-3**: Startup stops, with a message that names both settings and the Compose variables, when the console address is not a valid origin, has the same host name as the API address (a different port is not enough, since cookies ignore ports), has another scheme than the API address, or is the sites host or a name under it. `contract export` and the `account` commands need neither setting.

*What each host answers (when split)*
- **AC-4**: The console host answers only the console files, `/` (AC-8 of spec 0104), `/v1` endpoints of the `management` surface, and the few routes outside `/v1` marked `.ServedOnConsoleHost()`: `/oauth/authorize`, `/github/app/callback` and `/setup/probe/{nonce}`. Every other route (the `client` and `server` surfaces with their preflights, realtime, file links, `/fn`, `/mcp`, the OAuth metadata, register and token routes, the Google and Apple callback, the GitHub webhook, the TLS ask, `/healthz` and `/readyz`) answers `404` `route.not_found`. Its detail says that this address serves the console only, and names the API address. A new route is refused there unless somebody marks it.
- **AC-5**: The API host answers everything it did, except the console. `GET` and `HEAD` under `/console` answer `302` with `Cache-Control: no-store` to the same path and query on the console address (a browser carries the fragment over by itself), and so does `/` for a browser, to `/console/`. Two things stay: the unsubscribe page (`/console/unsubscribe/`) and the files a page loads (`/console/assets/` and other files that are not HTML). On the console host `/console/unsubscribe/` answers a `302` to the API address.
- **AC-6**: A plain HTTP request whose `Host` is exactly `localhost`, or a loopback IP address, is served as if there were no split, unless that is the API or console address itself (name and scheme). `orvano server init` claims the server that way, from inside the Docker network, also when the API host is `localhost`. The shipped Caddy never forwards such a request from outside: it talks HTTPS there, and an unknown name goes to the custom domain block. A proxy that forwards any `Host` over plain HTTP could, which gives the sender what the API address gave before the split: the same sign in with the same limits, and no browser of anybody else.

*Signing in*
- **AC-7**: Every endpoint that starts a console session in a browser (the claim, sign in, accepting an invitation, the console password reset and its request) carries `.OnlyOnConsoleHost()`. On the API host it answers `404` `route.not_found`, whose detail names the console address, before any password, token or throttle is touched. The console session cookie is not read on the API host, so a cookie left from before the split signs nobody in there. Bearer credentials (CLI logins, keys, user, agent and function tokens) work on the API host as before.
- **AC-8**: The session cookie does not change: `__Host-`, `Secure`, `HttpOnly`, `SameSite=Strict`, no `Domain`. So the browser keeps it to the console host. The `Origin`, `Sec-Fetch-Site` and `Orvano-Csrf` checks run as before; for the reset endpoints the expected origin is the console address. A request from a page on the API host, which is the same site but another origin, is refused by the origin check and by `Sec-Fetch-Site`, and gets no CORS header.
- **AC-9**: `orvano login` works against the API address, also with the CLI of `0.3.0-beta.2`. The start and the exchange carry `.OnlyOnApiHost()`: on the console host they answer `404` naming the API address, so no CLI stores the console address. The link the CLI opens is on the API address, the server the person named, and AC-5 sends the browser on to the console, where the code is approved.
- **AC-10**: The sign in for AI clients keeps its API address in the metadata, the issuer, `iss`, the token and register routes and the `/mcp` resource. `/oauth/authorize` on the API host answers `302` with `no-store` to the same route and the same raw query on the console address, before it reads or writes anything. There it runs as before, so the handle cookie and the consent page share the console host.

*Links and addresses*
- **AC-11**: Every link Orvano makes uses the address the table *Links* gives it. Two properties build them: `PublicUrl.Console(path)` on the console address and `PublicUrl.Origin` for everything else.
- **AC-12**: The console host is one of the instance's own hosts: no tenant can add it as a custom domain (names under it follow the same rule as names under the API host), a domain row that already holds it stops routing, and webhooks and project SMTP settings never connect to it (`OwnAddresses`).
- **AC-13**: The console shows the API address where a developer reads or copies one: a function's address, the server's address in the top bar, the SDK, CLI and MCP snippets, the Google and Apple callback, the GitHub webhook, file links. Without a split these are what they were. While the address is not known (loading, or the read failed) a placeholder stands there, never the console's own address, and it cannot be copied.
- **AC-14**: The setup check's `domain` and `https` checks cover both hosts. A problem with the API host shows first, then one with the console host, whose text names that host. When both pass, the detail holds one sentence per host. The console host is looked up and probed on its own (its own name, port and certificate), with the same rules and the same routing records. An API host that is local or a bare IP address answers what it does today, and the console host is not checked. The IDs, reasons, states and fields do not change.

*Running it*
- **AC-15**: The shipped Caddyfile serves both hosts from the one instance block, each with its own certificate, and an empty `ORVANO_CONSOLE_DOMAIN` gives exactly the configuration it gave before.
- **AC-16**: `orvano server init --console-domain <name>` writes `ORVANO_CONSOLE_DOMAIN` on a new server. It asks no new question. It refuses a name that is not a domain name, equals the domain, or is the sites domain or under it (`cli.usage`). The DNS check, the HTTPS check, the summary and the `--json` result (`console_domain`, null without one) cover it, and every "open the console" line of `server init`, `upgrade`, `rollback` and `restore` uses the console address. The `orvano login --url` line keeps the API address.
- **AC-17**: On a running server: add the DNS record, set `ORVANO_CONSOLE_DOMAIN` in `.env`, run `orvano server init` again (or `docker compose up -d`). The rerun reads the value from `.env`, never writes that file, and with a `--console-domain` that differs from it stops and says to edit `.env`. When the server's own `compose.yaml` or `Caddyfile` does not contain the text `ORVANO_CONSOLE_DOMAIN`, it stops and says to upgrade first. It also stops when a stored value is not a name or an address Orvano can start with, and when `ORVANO_CONSOLE_URL` names another host than `ORVANO_CONSOLE_DOMAIN`, since Caddy would serve one and Orvano trust the other. Each of these stops is `cli.server_console_domain` (exit `7`). Emptying the value and running it again removes the split; the API address serves the console again.
- **AC-18**: The docs have a page for it: the two host setup, adding it to a running server, removing it, what each address serves, how to get back in after a wrong name (empty it and start again), and that it separates browsers and does not hide the console from the network. The settings, install, setup check, Coolify and Dokploy, first run and CLI pages, `.env.example` and `deploy/README.md` name it. The threat model gets its rows with their tests.
- **AC-19**: Both layouts are proved through the real Caddy of the shipped Compose stack: one domain (`localhost`), then the same running server with `console.localhost` added for its console, then without it again.

## Decision

**Chosen option**: one optional setting, and a small stage right after routing that decides by the request's host. The console host serves the console and the `management` surface and refuses the rest by default. The API host serves everything but the console, which it redirects. Sign in exists on the console host only.

**Implementation skills**: `caddy-reverse-proxy` and `docker-compose-patterns` where spec 0002 and `deploy/AGENTS.md` do not already say it; `dotnet-aot-compat` rules hold for the CLI.

## Feature design

### The host of a request

`ConsoleHost` (`Orvano.Infrastructure/Api/ConsoleHost.cs`) answers one of four kinds from the `Host` header's name (and, for `Local`, the scheme), compared in lower case, in its IDN form, with a last dot cut and the port ignored:

| Kind | When | Serves |
|---|---|---|
| `Shared` | no console address is set | everything, as today |
| `Console` | the name is the console host | AC-4 |
| `Local` | plain HTTP to exactly `localhost` or a loopback IP address, and not the API address itself | everything, as today |
| `Api` | anything else, also an unknown or missing host | everything but the console and its sign in |

`X-Forwarded-Host` is not read, as today. A proxy that rewrites the `Host` header already breaks the origin check; the docs say to pass it on.

`ConsoleHostMiddleware` runs right after stage 5 (routing), before CORS, any credential and any rate limit, and only for requests from outside (an in process call of the MCP server was already let in by its outer request). It acts on a matched route only: no match keeps today's `404`, and routing's own `405` and `415` answers pass.

| Mark (`HostMarks`) | Meaning when split |
|---|---|
| none, surface `management` | both hosts |
| none, anything else | the API host only |
| `.ServedOnConsoleHost()` | both hosts, for a route outside `/v1` |
| `.OnlyOnConsoleHost()` | the console host only |
| `.OnlyOnApiHost()` | the API host only, for a `management` endpoint |

`HostMarkTests` reads every mapped endpoint: each one with `.SignsIn()` or `.IgnoresSession()` carries `.OnlyOnConsoleHost()`, except the start and exchange of the CLI login, which carry `.OnlyOnApiHost()`, and the list of `.ServedOnConsoleHost()` routes is exactly the three of AC-4.

The console files are no routes, so their part of AC-4 and AC-5 lives in `ConsoleFilesEndpoints`, in a step before the slash redirects and the static files. A file that is not a page is one under `/console/assets/`, or an existing file whose name does not end in `.html`. Everything else under `/console` is a page, a folder address and an unknown path included. The unsubscribe page is the path `/console/unsubscribe` and all below it. `/` keeps spec 0104's rule (`GET` or `HEAD`, and `Accept` names `text/html`). Methods other than `GET` and `HEAD` keep their `405`.

A tab that was open on the API host when the split was turned on shows the sign in form there. Sending it answers the `404` of AC-7, whose text names the console address; a reload goes there.

The Caddyfile's instance block starts `{$ORVANO_DOMAIN:localhost} {$ORVANO_CONSOLE_DOMAIN} {`: addresses may be separated by a space, and an empty value leaves nothing behind. Compose passes `ORVANO_CONSOLE_DOMAIN` to `caddy`, and to `orvano` `Api__ConsoleUrl: ${ORVANO_CONSOLE_URL:-${ORVANO_CONSOLE_DOMAIN:+https://${ORVANO_CONSOLE_DOMAIN:-}}}`.

Host branches (sites, function domains, custom domains) leave before all this and do not change.

### Links

The rule: a link a person opens now to work in the console uses the console address. An address kept outside Orvano (in an app, an email that lives for years, an AI client, GitHub) uses the API address, because that one never changes. A browser that opens a console path on the API address is sent on.

| Link | Address | Why |
|---|---|---|
| Invitation email and the link shown once | console | opened soon, signs in |
| Console password reset email | console | opened soon, signs in |
| Webhook turned off notice | console | a member opens it |
| Project overview's console link (`project.get_overview`) | console | a member opens it |
| Return from GitHub after making the App (`redirect_url` and the final redirect) | console | used once, within minutes, needs the nonce cookie of the console host |
| Agent consent page and its error page | console | same host as the handle cookie |
| Installer's "open the console" lines | console | a person opens it |
| CLI login link (`verification_url`) | API, redirected | the CLI opens a browser only on the server the person named; released CLIs keep working |
| GitHub App `url`, `setup_url`, webhook URL | API (`setup_url` redirected) | stored at GitHub for good |
| `callback_url` of Google and Apple | API | stored at Google and Apple |
| Unsubscribe page (`unsubscribe_url`) and the one click header | API | end users see it, in emails kept for years; the page stays there |
| Signed and public file links, file columns, thumbnails | API | apps use them |
| `/mcp`, `server_url`, OAuth metadata, issuer, `iss` | API | AI clients store them |
| Function addresses, API URL of the overview | API | apps use them |
| Custom domain routing target | API host, as today | DNS records point at it |
| Magic links, passcodes, verification and reset emails of a project's users | the app's own address, as today | never Orvano's |

`callback_url` today is `Auth:OAuth:CallbackBaseUrl`, else the request's own origin. When the request came to the console host it is `PublicUrl.Origin` instead; nothing else changes.

### Value sourcing

| Value | Source |
|---|---|
| Console origin | `Api:ConsoleUrl` normalized, else `PublicUrl.Origin` |
| Console and API host names | those origins' `IdnHost`, lower case |
| Host kind | the `Host` header after stage 1 |
| Names in the `404` details | the two origins, never the request |
| Redirect targets | the console (or API) origin, then the literal `/console` or `/oauth/authorize`, then the request's encoded path rest and raw query |
| API address in the console | `mcp_setup.get`'s `server_url`; a placeholder until it is known |
| Caddy's second name | `ORVANO_CONSOLE_DOMAIN` |
| CLI's console domain | the flag on a new server, `.env` on a rerun |
| CLI's console URL | `ORVANO_CONSOLE_URL` in `.env` when set, else `https://<ORVANO_CONSOLE_DOMAIN>`, else the public URL as today |

### Security

- The split is a gain for browsers: the console and what tenants make (function answers) stop sharing an origin.
- The default on the console host is refusal, so a forgotten mark closes a route and never opens one.
- No redirect target takes its scheme or host from a request, and the path always follows a fixed prefix.
- A tenant cannot get the console host as a domain (AC-12), and a request Caddy marked as a custom domain's never reaches the instance.
- The console address is trusted the way the public URL is: links with tokens go there, and the API host sends browsers there. A wrong name sends them to whoever owns it, so the docs say to add the DNS record and check it first, and the installer's DNS check names a host that does not point here.
- The split does not limit who can reach the console. Both hosts share the server's address and ports, so a firewall cannot tell them apart; an operator who wants a limit adds a rule for the console host in the proxy.
- Threat model: rows in B1, B2, B3, B7 and B13, each with its test.

### Critical test scenarios

1. No split: the full existing suite, untouched (AC-2).
2. Split: a table of every mapped route against both hosts (AC-4, AC-7, AC-9).
3. A full sign in, change, invitation, reset, CLI login and agent consent across the two hosts (AC-7 to AC-10).
4. A session cookie on the API host, a cross host `POST`, a preflight on the console host (AC-7, AC-8).
5. Redirects with odd paths (`//host`, encoded slashes, long queries) never leave the console origin (AC-5, AC-10).
6. A custom domain row holding the console host does not route (AC-12).
7. Both layouts, adding and removing the split, through Caddy (AC-15, AC-17, AC-19).

## Build plan

1. The thread: the setting with its checks, `ConsoleHost`, the stage and marks, sign in on the console host, the redirects. AC-1 to AC-8.
2. CLI login, agent OAuth, GitHub, `callback_url` and the unsubscribe page. AC-5, AC-9 to AC-11.
3. Own hosts, reserved names and the setup check. AC-12, AC-14.
4. Compose, the Caddyfile, `.env.example` and the smoke test's second layout. AC-15, AC-19.
5. The installer. AC-16, AC-17.
6. The console screens. AC-13.
7. Docs, the threat model, amendment lines in specs 0002, 0024, 0063, 0066, 0089 and 0091. AC-18.

No migration and no contract change.

## Consequences

- A member who bookmarked the console on the API host is sent on, and signs in once more on the console host.
- Links already sent with the console address stop working when the operator removes it or gives up its DNS name. Unsubscribe, file and GitHub addresses do not.
- A health check has to use the API address.
- An operator's own proxy needs one more host that points at `orvano`, with the `Host` header passed on.
- Two hosts mean two certificates and one more DNS record.
- A rollback to a version from before this spec ignores the setting: the console is back on the API address.
- A tool that signed in with a password on the API address over the console endpoints stops when an operator turns the split on. `orvano login` is the way.

## Follow-up

- [ ] The maintainer releases it with the next beta; production servers set it after that upgrade.

## Rationale

See [rationale.md](rationale.md).
