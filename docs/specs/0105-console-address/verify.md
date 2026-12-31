# Verify: Console address · spec 0105

Four runs back these steps. A box that is still open names who can close it.

Verified 2026-12-31, on one machine (arm64); CI repeats all of it on amd64, with Firefox and WebKit, and the install test on Ubuntu too.

- **C** (Compose): `deploy/smoke-test.sh`, the images of this change behind the shipped Caddyfile, over HTTPS. One server runs with `localhost` alone, then with `console.localhost` added for its console, then without it again.
- **I** (install): `deploy/install-test.sh`, the real `orvano server init` on a fresh server container, with the same change made on the running server.
- **T** (tests): unit tests, and integration tests on Postgres 17 with a real Mailpit and a GitHub stub; the CLI's tests; the console's Playwright suite on Chromium; the docs site's own tests.
- **S** (suite): `contract export --check`, `Orvano.SdkGen -- generate --check`, `beta-texts.py --check`, `release-test.sh`, the architecture tests.

## The setting

- [x] A bad address, the API address's own host, another scheme and a sites name each stop the start and name the settings → AC-1, AC-3 (T)
- [x] Without the setting one host serves everything, and every earlier test of sign in, OAuth, links and domains passes unchanged → AC-2 (T)
- [x] One domain through Caddy, before the setting and after it is taken out → AC-2, AC-19 (C)

## What each host answers

- [x] The console host refuses the client and server API, file links, `/fn`, `/mcp`, OAuth metadata, the webhook and `/healthz` with `404` `route.not_found` that names the API address → AC-4 (T)
- [x] The list of routes that answer on the console host is compared with the served routes, so a new one is refused until it is marked → AC-4 (T)
- [x] `/console/...` and `/` on the API host lead a browser to the console; the unsubscribe page stays, and leads back from the console host → AC-5 (T)
- [x] The same through Caddy, each host with its own certificate → AC-4, AC-5, AC-15 (C)

## Signing in

- [x] The claim, sign in, invitation, reset and its request answer `404` on the API host and count no failure → AC-7 (T)
- [x] A session cookie signs nobody in on the API host, one from before the split included → AC-7 (T)
- [x] The cookie is `__Host-`, `Secure`, `HttpOnly`, `SameSite=Strict`, with no domain; a change from the API address, from no origin or from another site is refused → AC-8 (T)
- [x] `orvano login` starts and ends on the API address and is approved in the console → AC-9 (T)
- [x] An AI client keeps the API address as issuer and resource; the consent page is on the console host → AC-10 (T)
- [x] Sign in, a refused sign in on the API host, a CLI login and the consent redirect through Caddy → AC-7 to AC-10 (C)

## Links

- [x] Invitations, console resets and the notice of a webhook that turned off hold the console address, read from the emails that arrived → AC-11 (T)
- [x] Topic emails hold the API address, in the text and in `List-Unsubscribe` → AC-11 (T)
- [x] GitHub returns to the console and pushes to the API address → AC-11 (T)
- [x] Google and Apple callbacks, the MCP setup and the overview name the API address → AC-11, AC-13 (T)
- [x] The console's top bar and a function's page show the server's address, and a placeholder that cannot be copied while it is unknown → AC-13 (T)

## Around it

- [x] No project can add the console's host as a custom domain, and it counts as this server for outgoing requests → AC-12 (T)
- [x] The setup check looks up and probes both hosts, the API's problem first → AC-14 (T)
- [x] `--console-domain` on a new server, the refusals, the plan, the summary and `--json` → AC-16 (T)
- [x] On a running server: the setting, a rerun, sign in on the new address, and back again → AC-17 (I)
- [x] A `compose.yaml` or `Caddyfile` that does not know the setting stops the rerun → AC-17 (T)
- [x] The docs page is in the Operate group with its sections, every page builds, and axe finds nothing → AC-18 (T)
- [x] The contract, the SDKs and the migrations are unchanged (S)

## After the merge

- [ ] `/docs/operate/console-address/` shows on the live site → AC-18 (the maintainer, once the `Website` run is green)
- [ ] On a real server with two DNS names and Let's Encrypt certificates, after the next release → AC-15, AC-17 (the maintainer)
