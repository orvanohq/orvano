# Review, fix/site-instance-death-settle, 2026-12-14

**Reviewed by**: Sonnet 5.5 (author on Opus 5.5)
**Scope**: 3 files, branch vs main (last commit 2797dd1b)
**Verdict**: Approve with nits

## Summary
SiteInvoker.FailedAsync now reads the container state through the same settle poll the function path uses, so an instance Docker still shows as running after a kill is not left in the pool. The claimed race is plausible and consistent with the code: the instance's log stream (InstanceEndedAsync) closes only when Docker's streams do, which is the same window in which inspect still says running, so one read could miss the death and the next request joined a dead instance. The fix closes the sequential case. A narrow concurrent window remains, and the answer differs when InstanceEndedAsync wins the pool race.

## Minor
### 🟡 Dead instance stays joinable while the settle wait runs, `SiteInvoker.cs:383-401`
**Problem**: The instance is taken out of the pool only after the poll ends (up to 5 s if it keeps reading as running, about 2 s in the OOM case). A request that arrives meanwhile still gets it from AcquireSite, fails the same way and polls too.
**Why it matters**: The sequential flake is fixed. Concurrent requests during that window still see crashed or out_of_memory. Before the change the window was shorter but permanent.
**Suggested fix**: Optional. Mark the instance suspect for AcquireSite while a FailedAsync poll runs, and clear the mark if it still runs after the settle time. Or accept it and note it in the spec.

### 🟡 Loser of the pool race reports crashed even when OOM was seen, `SiteInvoker.cs:401-402`
**Problem**: If InstanceEndedAsync (the log ended) takes the container first, `held` is false and the failing request answers `crashed` although `died` holds `out_of_memory`. The same was true before the change.
**Why it matters**: The failing request's code is nondeterministic (out_of_memory or crashed) depending on which path wins. A test that asserts out_of_memory on that request is still flaky. A concurrent request on the same dead instance also reports crashed.
**Suggested fix**: The `held` gate exists so a container the executor killed itself (probe, idle reap) is not blamed on memory. Use `died` when the state shows OOMKilled or exit 137 and the pool no longer holds the container only because the log path took it, for example by recording the removal reason on the RunContainer. Otherwise confirm AC-13 only checks the next request.

### 🟡 Failure on a healthy instance now costs up to 5 s and about 100 inspects, `SiteInvoker.cs:388`
**Problem**: Any HttpRequestException or IOException on a running instance (app reset a keepalive connection, the app closed the socket on a bad request) now waits the full settle time at one inspect per 50 ms, with CancellationToken.None, so a client abort does not stop it.
**Why it matters**: The 5 s answer delay is acceptable against the request timeouts (30 s). A burst of failures against one live instance means up to 32 requests times 20 inspects a second through the socket proxy.
**Suggested fix**: Pass the request's abort token, or poll the site path with a shorter Settle (the kill case settles within 2 s). Optionally, share one settle poll per container between concurrent failures.

## Nits
- ⚪ `SiteInvoker.cs:391`, a DockerException during the poll returns crashed and leaves a possibly dead instance in the pool (same as before).
- ⚪ `SiteInvoker.cs:427`, DiedHowAsync is now used only by InstanceEndedAsync; fine, just note the two paths differ.

## Strengths
- Reuses one settle loop (ContainerDeath.SettledAsync) for both paths, so there is a single definition of dead (Dead) and out of memory (KilledForMemory including exit 137).
- No change to SandboxPolicy or the sandbox wall (spec 0053). Strict nullability is respected, and the state-to-reason decision is a pure internal static method that is unit tested.

## Test coverage
DiedAsync is covered: running then dead, still running after the settle time, flagged while running, exit codes, and gone. FailedAsync itself (the pool removal and the held logic) is covered only by the Docker NextSiteTests, which is the flaky test. The concurrent-request window above has no test.
