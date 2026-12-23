# Review, claude/security-followups-697329, 2026-12-23

**Reviewed by**: Claude Sonnet 5.6, two fresh contexts (author on Claude Opus 5.6)
**Scope**: the branch vs main, one reader for the server and one for the stack, the executor, the CLI and the docs
**Verdict**: Changes requested, all fixed on the branch except the three choices at the end

## Summary
The design holds: neither reader found a request that gets past `docker-guard`, or one the executor needs that it refuses. The problems were at the edges: a page that no longer matched `compose.yaml`, a changed network that stopped an upgrade, and refused credentials the limiter still knew.

## Blocker
### 🔴 The Coolify and Dokploy steps left an invalid Compose file (fixed)
Step 2 deleted `caddy` and its volumes but not the new `caddy-volumes`. The page names both now, and `DocsSettingsTests` applies the page's deletions to `compose.yaml` and checks what is left.

## Major
### 🟠 A refused credential kept its place past a full limiter (fixed)
The OAuth callback, the code exchange and the passwordless sign in refused a used credential without forgetting it. Every path does now, and a revoked or expired key loses its place too (`OAuthCallbackTests`, `CallerAddressTests`).

### 🟠 IPv6 on the `edge` network stopped an upgrade (fixed)
Rated minor by the reader, raised after it was reproduced: Compose cannot change a network that is in use, so both `run` and `up` failed on a server from before. IPv6 moved to a new network, `client`, and a test keeps the shipped networks as they are.

## Minor (fixed)
- Issued links and states shared one memory with accepted keys, so many of them could push a key out. They are apart now, and the accepted side holds four times as many.
- A token that named a real signing key under another project made the limiter forget the key. It is remembered with its project.
- A locked email used up the attempts of the address it came from, though no password was tried.
- A webhook to one of the server's own addresses was refused only when sent. It is refused when saved too.
- The docs did not say that `ORVANO_SANDBOX_SUBNET_POOL` must lie inside a private range, nor that a platform install from before needs `ORVANO_PROXY_HOSTS`.
- The package check in `release-test.sh` passed when the comparison failed or found nothing.
- Two nits: a wide match on "quota" in `BuildDisk`, and the AppHost's health check on `docker-guard`.

## Kept as it is
- A guarded connect waits up to 5 seconds for a fresh answer about the server's own names while DNS is down. The fresher answer is the safer one, and the wait is bounded.
- The upgrade test still starts from the same `compose.yaml` it upgrades to. The test on shipped networks covers the case that broke; a start from a released bundle (`ORVANO_UPGRADE_TEST_FROM`) comes with the first release that has `orvano server`.
- The credential memory belongs to one process and is empty after a restart, as spec 0101 says.
