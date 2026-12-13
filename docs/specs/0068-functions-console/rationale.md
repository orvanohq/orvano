# 0068. Functions console: rationale

## Context

The console's Functions page is a stub. Functions are complete on the server: runtimes and builds with a live log (spec 0055), deployments, limits and secrets (spec 0060), HTTP triggers, direct calls, run records and the member's `function.test_invoke` (spec 0062), event and cron triggers (spec 0064), the tenant log stream with a `function` filter (spec 0065) and GitHub push deploys with a per function link (spec 0066). Each of those specs left a follow up for feature 61 naming the console part it owes. Every operation the console needs is a `management` operation the TypeScript SDK already generates, including the multipart upload of `function_build.create`.

Four forces shape the console. First, functions run tenant code, so everything they print or answer (build logs, run logs, invoke answers) is hostile text on the console's origin: it must render as text only, with control characters visible. Second, functions run up to 5 minutes and uploads go up to 100 MiB, past the console transport's 30 second timeout. Third, the tenant log stream has no push protocol: `log.list` is a bounded search with 60 calls a minute per caller, and a run's lines reach the stream when the run ends, with times up to 5 minutes in the past, so a naive "since the last time I saw" poll silently misses them. Fourth, secret values must never be readable after they are set, by anyone, including through the console's own cache.

The workspace is `console/` (Next.js static export, spec 0003); the feature is Alpha, with the console's rules: WCAG AA in both themes, roles shown and enforced, every call through the SDK.

## Options considered

### Option 1: Console only, Storage style area, polling logs (chosen)

A `FunctionsFrame` with a panel of functions and tabs per function, every page on the existing operations; a second transport for the two long calls; a live log view that polls a sliding six minute window newest first and merges by ID.

**Pros**:

- No server, contract, SDK, event or error change; no pinned list churn while two other features change those lists.
- Same layout and code shapes as Storage and Database, so a person already knows the frame and a contributor already knows the code.

**Cons**:

- Polling costs a search every 3 seconds per open Logs tab.
- No upload progress percentage.

### Option 2: Add a log follow endpoint (long poll or server sent events)

A `log.follow` operation that holds a request open and pushes new entries for a function.

**Pros**:

- Fewer searches; entries arrive within a second.

**Cons**:

- A new long lived `management` surface, a contract change and SDK churn in a console feature; spec 0065 chose "no streaming protocol in the contract" on purpose.
- Late entries (a run's lines at its end) still need the same merge by time.

### Option 3: One long page per function instead of tabs

Every section of a function on one scrolling page.

**Pros**:

- One route; nothing to navigate.

**Cons**:

- The live log, the build log follow and the run list all poll; on one page they all run at once and spend the rate limits together.
- A long page is harder to use by keyboard and screen reader than a tab strip.

## Rationale

Option 1 keeps the feature where its scope row puts it (the console) and on the design the other console areas already use. The server already answers everything; the only hard part is the live log, and a client side follow rule (a window as long as the longest run, newest first, merge by ID, a page budget) handles the late entries a streaming endpoint would need to handle too, inside `log.list`'s rate limit. The long call transport is the smallest change that lets a five minute test call and a large upload finish. Secrets stay project wide because spec 0060 made them so; putting them inside one function's tabs would suggest otherwise.

Recommendations made without a question (the parent session asked for an autonomous run and `docs/design/spec.md` settles the product): tabs over one page (Option 3's cons); `?function=<name>` over the ID (paths take the name and it never changes; runner up the `fnc_` ID, which would need a lookup for every call); a 3 second poll (runner up 2 seconds, 30 searches a minute, too close to the limit with a second tab); the invoke form kept out of storage (runner up session storage per function, refused because headers may carry tokens); escaping control characters as `\xNN` (runner up stripping ANSI colour codes, refused because hidden bytes are what a person debugging needs to see).

## References

Project sources: specs 0003, 0011, 0052 (the area pattern), 0055, 0060, 0062, 0064, 0065, 0066; `console/AGENTS.md`; `contract/openapi.json`.
