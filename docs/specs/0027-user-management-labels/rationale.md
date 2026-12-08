# 0027. User management and labels: rationale

## Context

Since feature 18 every sign in method creates rows in `auth.users`, but nobody can list them, find one, change one or remove one. A server key can create a user, read one by ID, start a session and end all sessions (spec 0016), and that is all. Each earlier Auth spec left work for feature 28: spec 0016 a blocked user and a delete that cascades sessions; spec 0018 email and password changes by an admin and the squatted password case; spec 0021 switches for the passwordless methods and cleanup of an old address's tokens; spec 0022 the console page for the Google and Apple settings and identities on a user page; spec 0025 the native client IDs field; spec 0026 the Auth tab strip it built for this feature.

The design spec fixes the outline: labels are simple tags set by server keys or the console and used in permissions as `label:<label>`; the console has a user list with search, a user page, block and unblock, delete and revoke sessions; a Sign in methods page holds the Google and Apple setup. It leaves open how labels reach permission checks while access tokens live 15 minutes, what blocking does to live sessions, what the page can switch, how much identity linking arrives now, what else an admin may change, and the exact label format.

Several forces shape the answer. The console reaches only `management` endpoints and server keys only `client` and `server` ones (spec 0006), yet the design asks both to manage users. Feature 29 compiles `label:<label>` rules into row level security and needs a format it can match exactly and claims that are never wrong about access. Every sign in method already ends in one call (`SessionStarter.StartInAsync`) under a lock on the user row, and every request with an access token already reads its session row, which makes immediate effects cheap. Deleting a user touches personal data that also sits in the append only audit log and in other modules' rows, and spec 0016 already kept emails out of the audit log for this reason. The feature is Beta: a missed sign in path that ignores a block or a closed method is a security hole.

## Options considered

### Option 1: Twin endpoints over shared handlers, one PATCH, labels in the token and read fresh

Map each user action twice, on `/v1/users` (`server`, scope marks) and `/v1/auth/users` (`management`, role marks), both calling one handler. All field changes go through one `PATCH`. The token carries labels for apps, and the identify stage reads current labels for Orvano's own checks.

**Pros**:
- Keeps spec 0006's one surface per endpoint and the SDK split intact.
- One code path per action, so the console and the backend can never disagree.
- Immediate effect for permissions at the cost of one join in a read that already happens.

**Cons**:
- Twice the operations in the contract and twice the contract cases.
- The token's claim can lag the truth by up to one access token lifetime.

### Option 2: Let console sessions call the `server` endpoints

Widen the surface table so an account session (with a role) may call `server` user endpoints, mapping each action once.

**Pros**:
- Half the operations; no twins.

**Cons**:
- Breaks the rule every earlier spec relies on (session callers limited to `management`, spec 0010), including the CSRF and role checks keyed to it.
- The management SDK would have to reach into the server target, mixing two SDK surfaces.

### Option 3: Management only, plus a single server endpoint for labels

Build the console endpoints on `management` and add only `PUT labels` on `server`.

**Pros**:
- Fewest operations; matches the design spec's minimum (labels by server keys).

**Cons**:
- A backend could not block, delete or search users, though `auth.write` already promises it (spec 0013).
- A second labels path to keep consistent with the console's.

### Option 4: Labels only in the access token

Keep Option 1's surfaces, but let permission checks trust the token's `labels` claim, with no per request read.

**Pros**:
- No join in the token read; claims are self contained.

**Cons**:
- A removed `admin` label keeps working until the token expires, up to 15 minutes; blocking would also need its own per request check.

## Rationale

Option 1 is the only one that serves both callers the design names without bending spec 0006 or spec 0010's surface rules, and sharing the handler removes the real risk of twins (two behaviors). The cost is contract volume, which the generator and contract tests absorb.

Reading labels fresh is nearly free because the user token stage already reads the session row on every request; adding the user row's labels to that query gives feature 29 claims that are exact, which matters most for the labels that grant power (`admin`). The token claim stays for apps that only need a hint, with its lag documented. Blocking by ending sessions reuses the same per request read: a deleted session already fails the next request, so no new check is needed on the hot path, and the single check in `StartInAsync` covers every sign in method because they all end there under the user lock, which also settles the race with a parallel block or delete.

Keeping the method switches in their own row follows spec 0026's settings pattern without mixing a second page's fields and events into `security_settings`. Running the switch checks before the auth limits means a closed door never burns a user's attempts. Staying silent on passwordless sends for blocked users and closed sign ups preserves spec 0021's equal answers, so the switches give a stranger no new way to tell accounts apart.
