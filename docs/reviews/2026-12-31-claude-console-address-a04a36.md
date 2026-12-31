# Review, claude/console-address-a04a36, 2026-12-31

**Reviewed by**: claude-sonnet-5-6 (author on claude-opus-5-6)
**Scope**: the whole change of spec 0105, before its first commit, against main (9162df81)
**Verdict**: Changes requested, all made (see the end)

## Summary
An optional console address: `Api:ConsoleUrl`, one class that tells the two hosts apart, host marks on the few routes that differ, and the same setting through Compose, Caddy, the CLI, the setup check and the docs. The review read the code and ran nothing. It found no security weakness: nothing starts or uses a member's session on the API host, and nothing extra answers on the console host. Two cases take the console or the whole server down.

## Major
### 🟠 A console on an international name is never recognized, `server/src/Orvano.Infrastructure/Api/ConsoleHost.cs`
**Problem**: ASP.NET Core turns a punycode `Host` into Unicode, and the setting is compared as punycode. With `ORVANO_CONSOLE_DOMAIN=xn--bcher-kva.example`, every console request counts as the API host.
**Why it matters**: the console redirects to itself without end and nobody can sign in. The CLI's own hint suggests punycode.
**Suggested fix**: compare the name in one form, with a test.

### 🟠 A rerun does not check the stored console domain, `cli/Orvano.Cli/Commands/Server/ServerInit.cs`
**Problem**: `ORVANO_CONSOLE_DOMAIN=https://console.example.com` in `.env` passes every check of `orvano server init`. Orvano then gets `https://https://...` and refuses to start.
**Why it matters**: the API goes down over a typo, and the docs page says a typo leaves the API working.
**Suggested fix**: stop before the restart, and say on the page what happens without the CLI.

## Minor
- 🟡 `ConsoleHost.cs`: a console on `localhost` also claims plain HTTP from inside the server, so `orvano server init` waits for `/readyz` until it gives up. AC-6 says name and scheme.
- 🟡 `ServerBackups.cs`: after a rollback to a version without the setting, `.env` still holds it, and the CLI prints a console address nothing serves.
- 🟡 `CliErrors.cs`: the hint of `cli.server_unreachable` still names the main domain for the setup page.
- 🟡 `operate/console-address.mdx`: "every address you copy is the API address" is not true of an invitation link or a site's address.

## Nits
- ⚪ `ServerSetup.cs`: only `localhost` counts as a local name, so `console.localhost` waits 90 seconds for a public certificate and then warns.

## Strengths
- A refusal runs before CORS, credentials, rate limits and idempotency, so a wrong host counts nothing and reads nothing.
- Redirect targets come only from the settings, and `X-Forwarded-Host` is never read.
- Without the setting the code takes the same path as before.

## What was done about it

- **Major, international names**: fixed. The `Host` header is read as it was sent. Test: `An_international_name_is_compared_as_the_browser_sends_it`.
- **Major, the stored value**: fixed. `orvano server init` stops with `cli.server_console_domain` before it restarts anything, for `ORVANO_CONSOLE_URL` too, and the docs page says what happens when you skip that command. Test: three new cases of `A_rerun_stops_before_the_restart_when_the_console_domain_cannot_work`.
- **Minor, a console on `localhost`**: fixed. Test: `A_console_on_localhost_leaves_plain_http_from_inside_the_server_alone`.
- **Minor, after a rollback**: fixed. The address is named only when the server's `compose.yaml` knows the setting. Test: `Restore_names_the_console_address_only_when_the_files_serve_it`.
- **Minor, the hint and the docs line**: fixed.
- **Nit, local names**: fixed, any name under `localhost` counts as local.
