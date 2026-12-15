# Review, feat/setup-check, 2026-12-15

**Reviewed by**: fresh model reviewer (author on Sonnet 5.5)
**Scope**: 65 files, branch vs main
**Verdict**: Changes requested

## Summary
Adds `GET /v1/setup/checks` (eight live checks, single flight, short in memory cache), per module `ISetupCheck` sources, the host probe (`InstanceProbe`, `/setup/probe/{nonce}`), `SmtpSender.ProbeAsync`, and the console Setup check page, notice and links. The design follows the spec closely and the security posture is sound: the probe uses no proxy or redirect, reads at most 256 bytes, sends nothing secret, logs nothing, and the SMTP probe sends no message. The headline gap is that the real socket and TLS transport, the part of this feature with the most security weight, has no test at all, although the spec promised them.

## Major
### 🟠 The real probe transport and certificate callback are untested, `server/src/Modules/Orvano.Modules.Sites/Setup/InstanceProbe.cs:116`
**Problem**: `HttpProbeTransport` (ConnectCallback, accept all callback, `ProbeCertificate` reading, 256 byte cap, no redirect, issuer parsing) has no test. The unit and integration tests drive `InstanceProbe` only through a fake `IProbeTransport`; grep finds no test that names `HttpProbeTransport`, `SslStream` server for it, or `HttpProbeTransport.Read`. The spec's Test plan promises a local TLS listener test for a trusted chain, a self signed certificate, a name mismatch, an expired certificate and a listener answering another value (AC-7, AC-8, AC-10).
**Why it matters**: `https` verdicts (`trusted`, `untrusted`, `expiring`) and the "never follow a redirect, never read more than 256 bytes" guarantees rest entirely on this code. A regression (for example the callback no longer recording errors, or a redirect followed to another host) would pass CI and give wrong answers or widen an outbound path.
**Suggested fix**: Add the listener based tests the spec describes (an internal test constructor or hook to lift the loopback screen), covering the five cases plus a 302 reply and an oversized body.

## Minor
### 🟡 Local instance host with a public sites domain reports `sites_dns` as unreachable, `server/src/Modules/Orvano.Modules.Sites/Setup/HostSetupChecks.cs:66`
Probing runs only when the instance host is not local, so for a local `Api:PublicUrl` and a public `Sites:BaseUrl` every sites address gets a defaulted `NotReached` verdict and the row says "could not reach itself there", which is a lie, not a failed probe. Either skip the verdict (report the records only) or say the probe was not run.

### 🟡 `signed_in` is claimed when no credentials were saved, `server/src/Modules/Orvano.Modules.Email/Smtp/SmtpSetupCheck.cs:46`
`ProbeAsync` authenticates only when a username is saved, but the passed detail always says "Orvano signed in to host:port". With no username it only connected (and a server that needs auth would fail later). Word it as "connected" when there is no username.

### 🟡 Address screen is narrower than the "never a metadata address" intent, `InstanceProbe.cs:63`
IPv4 `169.254/16` is blocked, but NAT64 (`64:ff9b::/96`), 6to4 (`2002::/16`), IPv4 compatible (`::a.b.c.d`) forms of it and `fd00:ec2::254` / `100.100.100.200` pass `Screen`. The probe is admin only, sends a fixed GET and returns only reached/other/not reached, and the DNS is the operator's, so the risk is small; still, map NAT64, 6to4 and compatible forms back to their embedded IPv4 before screening, and note the private IPv6/CGNAT metadata addresses as accepted.

### 🟡 Scope disposed under a source that ignored its token, `server/src/Orvano.Infrastructure/Setup/SetupChecks.cs:122`
After `WaitAsync(timeout)` fires, `await using var scope` and `using var cancel` are disposed while the abandoned `RunAsync` may still use scoped services (Npgsql, HTTP clients). Expect `ObjectDisposedException` noise in a task nobody observes. Harmless today, but let the source finish (or cancel and await briefly) before disposing, or observe the abandoned task.

### 🟡 The console's "fresh" flag is consumed by whichever query runs first, `console/src/setup-check/setup-check.ts:16-30`
`changedSinceLastRun` is a module global cleared when any `useSetupChecksQuery` function starts, including the Projects notice query or a request that is then aborted or fails. After an SMTP save the next page read can still use `max_age=15` if another query (or a failed one) took the flag. Keep the flag until a request succeeds, or key it into the query function per key.

### 🟡 No feedback when Check again returns a cached run, `console/src/setup-check/setup-check-page.tsx:94`
Inside the 5 second minimum interval the server returns the same `checked_at`, so the "Checks finished" announcement (keyed on `checked_at`) never fires and screen reader users hear nothing after pressing Check again. Announce on every completed recheck.

### 🟡 No test of `ProbeAsync` against a server that refuses the password, `server/tests/Orvano.IntegrationTests/SetupCheckTests.cs:184`
Only a closed port and a no auth Mailpit are exercised end to end. The spec's "wrong password with auth on, password nowhere in the answer or logs" case is covered only through `Judge` on hand built failures. Add the Mailpit auth case and assert the password is absent from the detail.

## Nits
- ⚪ `console/src/instance-settings/github/app-details.tsx:1`, `github-section.tsx:1`, the new `forgetSetupChecks` import sits above the third party imports; keep the file's import order.
- ⚪ `console/src/setup-check/setup-check-notice.tsx:27`, a `role="status"` node inserted already filled is often not announced; render an empty live region and fill it, or accept as is.
- ⚪ `server/src/Orvano.Infrastructure/Setup/SetupChecks.cs:129`, `WaitAsync(timeout, TimeProvider.System)` ignores the injected `time`, so tests of the timeout use real time.

## Strengths
- The probe is tight by construction: connect only to the given address, `UseProxy` off, no redirect, no cookie, `ActivityHeadersPropagator = null`, 256 byte read, per address and overall deadlines, and a fixed time compare of the answer.
- Probe route validates a canonical 43 character base64url nonce, answers `no-store`, and sits outside `/v1` and the contract; the HMAC purpose is dedicated.
- `SmtpSender.ProbeAsync` reuses the exact connect, trust and AUTH path of a send through one `ConverseAsync`, sends no message, caps the timeout at 10 seconds, and the failure text path is the already vetted one.
- `SetupChecks` single flight is correct (the assignment of `_running` is under the lock that the finishing task needs), failed runs are reused for at most 15 seconds, failures log only IDs and exception type, and startup coverage check names a missing or doubled ID.
- Console: rows carry text status badges (not colour alone), `aria-busy`, a polite live region, labelled progressbar, SR suffixes on repeated buttons, tokens only, management client only.

## Test coverage
Strong around pure logic (`SetupCheckUnitTests`, `SetupHostCheckUnitTests`: address screen, verdict judging, nonce, lookup limits, check_failed, single flight), integration tests for the read, role refusal, no writes, route behaviour and SMTP/runner/GitHub, and Playwright plus axe for the console. Gaps: the real `HttpProbeTransport` (Major above) and the SMTP wrong password case. `DomainDnsAllowListTests` is correctly widened to the one extra file.

## Resolution (same day, before the pull request)
- 🟠 Real transport: `ProbeTransportTests` drives `HttpProbeTransport` against a local TLS listener: a trusted chain (through the test only `TrustRootsForTests`), a self signed certificate under the system's trust, a name mismatch, an expired certificate, the expected and another answer through `InstanceProbe` (with the test only `ProbeLoopbackForTests`), a loopback listener never contacted without the hook, a `302` never followed, a body cut at 256 bytes, and a request with SNI and `Host` set and no `traceparent`, cookie or credential under an active trace.
- 🟡 `sites_dns` with a local instance host is now `optional`, reason `instance_local`, with no lookup and no probe (spec AC-9, the reasons and details tables and the docs page amended; `SetupCheckTests` covers it).
- 🟡 The `signed_in` detail says "connected to" when no username is saved (spec AC-15 and details table amended).
- 🟡 `Screen` judges the IPv4 address inside mapped, NAT64, 6to4 and IPv4 compatible addresses, and refuses `fd00:ec2::254` and `100.100.100.200`.
- 🟡 An abandoned source keeps its scope until it ends, and its end is observed (`A_source_that_ignores_its_token_keeps_its_services_until_it_ends`).
- 🟡 The console's fresh read flag stays until a fresh read succeeds (a Playwright test fails the fresh read and checks the Projects notice still asks for `max_age=0`).
- 🟡 Check again announces every finished recheck, also when the server answers the same run.
- 🟡 `SetupCheckTests` adds Mailpit with auth on: a wrong password is `auth_failed` with the server's `535` and the password nowhere in the answer or logs, then the right one is `signed_in` with no message sent.
- ⚪ Import order fixed; the notice's status line is mounted empty and filled; the source timeout uses the injected `TimeProvider`.
