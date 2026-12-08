# 0031. CLI core: rationale

## Context

The `orvano` binary exists (feature 40 builds it for six platforms) but does nothing beyond `--version`. Feature 36 is the thinnest CLI thread: sign in, link a folder to a project, and run migrations. More than the commands themselves, it sets the rules every later command follows (features 66, 67, 68, 71 and 73), and those rules are read by coding agents as much as by people. So the output must be machine readable, the failures must be told apart without parsing prose, and nothing may wait for a keypress when no human is there.

Three earlier decisions box the design in. The migration endpoints of spec 0028 are `management` only and people only: an API key gets `403`. So whatever the CLI holds must be a management caller, and a CI pipeline that runs migrations needs the same kind of credential, not a key. Spec 0010 built console sessions as opaque, hashed tokens in a host only cookie with CSRF, and said a CLI login "is a `management` caller with no cookie, so it needs its own credential kind"; spec 0011 added that it "must set `CallerRole` from the membership". And the CLI may reference `Orvano.Wire` only (MIT, Native AOT), so it cannot reuse the server's types or the generated TypeScript client; it speaks plain HTTP with source generated JSON.

The sign in itself is load bearing for security. A CLI that runs on laptops, over SSH, inside containers and inside agents cannot rely on a browser redirect reaching it, and should never ask for the console password in a terminal. Whatever token it ends up with carries the person's whole console role, often admin, and lives in a file on disk. It must be visible in the audit log, end when the person signs out everywhere, and not become a quiet backdoor.

Feature 29 (permission engine and RLS) is being built at the same time in the Database and Auth areas, so this feature keeps out of the Database module and keeps its Auth changes to what the CLI sign in needs.

## Options considered

### Option 1: An Orvano device code flow that mints a CLI login stored beside console sessions

The CLI asks the server for a device code and a short user code, shows the code and a console link, and polls. The person opens `/console/device/`, signed in to the console, checks the code and approves. The next poll gets an opaque `orl_` token, stored hashed as an `auth.account_sessions` row of kind `cli`. The token is a bearer credential that `Identify` turns into the account with its live role, for `management` endpoints only. The endpoints follow the device code grant's states and timing (RFC 8628) but answer as Orvano problems.

**Pros**:
- Works anywhere the CLI can make an HTTPS call: SSH, containers, agents, CI runners with a human approving from elsewhere.
- No password in a terminal; the console's own sign in, throttle and future SSO stay the only way in.
- Reuses the session table, so sign out everywhere, password change and reset, account deletion and the trim end CLI logins with no new code.
- Every approval is an audited, human act with an IP; the CLI's own errors, retries and exit codes reuse the API's problem codes.

**Cons**:
- Two new anonymous endpoints and a console page to build, test and keep accessible.
- Device code phishing: someone can send you a link to approve their request. The page never takes a code from a link, so you must type the code your own terminal shows; it also names your account, role and IP next to the request's. These still rely on people reading them.
- Not a standard OAuth token endpoint, so a generic OAuth client cannot use it.

### Option 2: A standard OAuth 2.0 device authorization grant at `/oauth/device_authorization` and `/oauth/token`

Build the OAuth authorization server now: form encoded requests, `grant_type=urn:ietf:params:oauth:grant-type:device_code`, OAuth error bodies, client IDs, and access plus refresh tokens.

**Pros**:
- Any OAuth library can sign in; the same server later serves MCP clients (features 38 and 39).
- Short lived access tokens with refresh limit the damage of a leaked access token.

**Cons**:
- Builds feature 39's OAuth server (dynamic client registration, scopes, consent) inside a CLI feature, in the Auth area while feature 29 works there.
- OAuth error bodies break the "every error is problem+json with a `code` and a `hint`" rule, so the CLI handles two error shapes.
- Refresh token rotation for a CLI that runs from cron or CI adds failure modes (two runs refreshing at once) for little gain over a revocable opaque token.

### Option 3: A loopback redirect (the browser sends a code back to `http://127.0.0.1:<port>`)

The CLI listens on a local port, opens the browser at a console page that redirects back to it with a one time code, and swaps the code for a token (the `gcloud` and Firebase pattern).

**Pros**:
- One click, no code to compare; feels instant on a laptop.
- No polling.

**Cons**:
- Breaks over SSH, in containers, in WSL with a Windows browser, in remote dev boxes and inside agents, which are exactly where an AI native backend's CLI runs.
- A local listener in a Native AOT binary, port conflicts and firewall prompts on Windows.
- Still needs a fallback for headless use, so it is two flows instead of one.

### Option 4: Email and password typed into the CLI

`orvano login` prompts for the console email and password and calls a new endpoint that returns a CLI token.

**Pros**:
- Smallest to build: no page, no polling.
- Works headless if the password is piped in.

**Cons**:
- Puts the console password in terminals, shell history and CI secrets, which is what a CLI token exists to avoid.
- Shares the console sign in throttle, so a misconfigured CI job locks the person out of the console.
- Will not survive single sign on or passkeys for console accounts later.

## Rationale

Option 1 is chosen because it meets the forces head on. The CLI must work where no browser can reach it back (Option 3 fails there) and must never hold the password (Option 4 fails there). The token must be a `management` caller with the live role, revocable by every existing "sign out" path. Storing it as a session kind gets that from code that already exists and is already tested, instead of a parallel table that every revocation path would have to remember. Option 2's OAuth server is the right long term home for MCP clients, but building it here would pull feature 39 into feature 36, change the error contract, and work in the same Auth files as feature 29. Option 1 keeps the device grant's proven timing and states, so moving to a real OAuth endpoint later changes the wire, not the user's experience.

The engineer's answers set the rest. CI uses the same CLI login token, printed once by `--print-token`, because API keys cannot reach migrations and agent tokens (feature 38) do not exist yet; the cost is that a CI secret acts as a person, which the docs state and feature 38 fixes. A 30 day idle and 90 day cap keep a forgotten laptop file from living for ever, while sparing people a monthly sign in. An owner only file was picked over the OS keychain because the AOT binary would need three native code paths and still a file fallback for containers and CI. The link file is local (`.orvano/link.json`) so switching between `myapp-dev` and `myapp-prod` is not a commit, and `orvano.json` stays the description of the project's content for feature 66. Applied migrations are matched by `description` so this feature needs no Database module change while feature 29 works beside it; the known edge (a console migration with a file's exact name) is reported as such by `status`.

The CLI rules are chosen for agents first. Exit codes are classes, because an agent decides what to do next (fix input, sign in, confirm, retry later) from a small number, while the exact cause is the JSON `code`. Errors go to stderr as one JSON object, so stdout is always either the result or empty. `db migrate up` checks all pending files with one dry run plan before applying any, because a half applied set (the first file in, the second refused for a missing `--confirm`) is the worst state to leave an agent or a CI job in. Beta is chosen because the scope puts sign in, sessions and tokens at Beta, and this feature mints a credential with the person's whole role.

The smaller calls (prefix `orl`, the user code alphabet and hashing, per kind caps, the throttles, the event split between approval and exchange, the precheck, discarding failed plans, hand written HTTP over Wire, the test project's reference to the executable) each follow an existing project pattern, named in the Decision list of `index.md`.
