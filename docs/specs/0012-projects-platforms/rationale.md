# 0012. Projects and platforms: rationale

The decision record for [spec 0012](index.md). `/develop` builds from `index.md` and may skip this file.

## Context

Spec 0005 built the inside of a project: its row, its schema, its two database roles, and a provisioner that makes all of them in one transaction. Nothing outside the tests can reach that provisioner yet. A person who has claimed an instance and invited their team (specs 0010 and 0011) still lands on a console whose Projects page is a stub, so there is nothing to build an app against. This feature is the first one that gives a member something of their own on the server.

Four earlier specs left work here on purpose. Spec 0005 said projects have no status and that this feature designs deletion. Spec 0006 defined the `Orvano-Project` header and the two CORS header lists but no stage that uses them. Spec 0009 added a call that deletes a project's data key and said this feature calls it. Spec 0010 said the project is set on the request in `Identify`, after the session. Each of these is a small promise, and together they are the thread that every tenant feature from 15 to 37 pulls on: how a request names its project, how a module learns that a project is gone, and which browser pages may read the API.

The design spec pulls two ways in two places. Its model table types platforms by framework (`flutter-ios`, `flutter-android`), while its console table says "web, iOS, Android". And the scope gives this feature "a signing key" for each project, while the feature that signs anything with it, with rotation and a JWKS endpoint, is feature 18 in another module. Both had to be settled before any table was written.

The forces: this is a self hosted product run by small teams, so every extra state or background step is something a self hoster must understand at 2am. It is also a product whose callers are often coding agents, so a destructive call must be previewable and its errors must say what to do. Module boundaries are a hard rule (modules talk through `Orvano.Contracts` and events, never each other's tables). And the tier is Alpha with a Tracer Bullet build, so the first slice must run the whole pipe, from a console click through the header to a row behind the project wall.

## Options considered

### Option 1: Delete at once, the project from a header, exact origins, a signing key from Auth

A delete runs in the provisioner's owner transaction and drops the schema, the roles, the platforms, the row and the data key together. Projects are addressed at `/v1/projects`; everything inside a project is addressed without the project in the path and takes it from `Orvano-Project`, starting with `/v1/platforms`. Platforms are `web`, `ios` or `android`, with a web platform holding one exact origin (any port on a loopback host). CORS is ASP.NET Core's middleware reading an in memory copy of the registered origins. The Auth module owns the signing key and makes it in a job queued by `project.created`.

**Pros**:
- Create and delete are both one transaction, so a project is never half there.
- No status column, so no request path has to ask "is this project alive".
- The header, the wall on a real table and the role marks are proven by the platform endpoints right away.
- The signing key lives where it will be used, and module boundaries hold.

**Cons**:
- A delete is final; the only undo is a backup of the whole instance.
- A very large schema makes the delete heavy, and it holds a request open while it runs.
- A project has no signing key for a short moment after creation.
- Exact origins are stricter than what some teams are used to.

### Option 2: A grace period before a project is purged

A delete marks the project (`deleted_at`), every request for it is refused, and a scheduled job purges it after some days. An admin can restore it until then.

**Pros**:
- A mistaken delete is cheap to undo.
- The request returns fast; the heavy drop happens in the background.

**Cons**:
- Every project scoped request must check the mark, and every list must filter it, forever.
- The name stays taken until the purge, or the unique index needs a condition, which is how ghost data starts.
- It needs a restore endpoint, a purge schedule, a setting for the period and a console view of deleted projects.
- Data a user asked to delete stays on disk for days, which is a surprise for anyone deleting for privacy reasons.

### Option 3: The signing key inside the create transaction

The provisioner calls an `Orvano.Contracts` interface that Auth implements, on its own owner connection and transaction, so the key commits with the project.

**Pros**:
- A project never exists without its key.
- No consumer, job or repair step.

**Cons**:
- Auth would write inside another module's owner transaction, the one place meant to stay small and DDL only.
- Protecting the private key creates the project's data key in its own transaction (spec 0009), so a rolled back create would leave a data key for a project that never existed.
- Creating a project would fail whenever key generation or the master key has a problem, though nothing needs the key yet.

### Option 4: Platforms as Appwrite has them

A platform stores a hostname (any scheme, any port) and a type per framework, and a request from a browser origin that is not registered is refused with `403`.

**Pros**:
- Familiar to anyone moving from Appwrite.
- Easiest to fill in: no scheme or port to think about.
- A stray page cannot even send a blind write.

**Cons**:
- `http` and `https` count the same, which is too loose to reuse for OAuth redirects.
- The type list grows with every SDK, and the server can check none of it.
- The `403` is not real protection (anything outside a browser drops the header) yet every client endpoint and every SDK error path must know it.

## Rationale

**Deleting at once** follows from two things already true in this codebase. Postgres runs DDL inside transactions, which is why spec 0005 could create a project with no intermediate state, and the same holds for dropping one. And spec 0009 made a project's data key the thing that makes deletion final: once that row is gone, every secret of the project is unreadable. A grace period fights both. It adds a state that each of the next twenty features would have to respect, to protect against a mistake that the admin only role, the typed name in the console, the dry run in the API and the instance backup already guard. The engineer chose it knowingly, and a later spec can still add a grace period if self hosters ask.

**The header over the path** is what the design spec says ("the project comes from the `Orvano-Project` header or from the API key"), and the only open question was where to prove it. Putting platforms under `/v1/projects/{project_id}/platforms` would have read nicely but left the header, the Projects stages and the first walled EF Core table untested until feature 18. With a Tracer Bullet build that is backwards: the riskiest pipe should carry water first. Projects themselves keep the ID in the path, because a project is the organization's resource, not something inside a project. Splitting the work between `Identify` (resolve) and `Authorize` (refuse) keeps spec 0010's rule that nobody without a session learns anything, here whether a project ID exists.

**Typing platforms by what can be checked** settles the design spec's two lists. The server can compare an origin; it cannot tell a Flutter app from a native one, and should not pretend to. Exact origins were chosen over hostnames and wildcards because the same list will bound OAuth redirects in feature 21, where a loose match is a way to steal tokens. The loopback exception is the one place strictness would only hurt: local dev servers change ports constantly, and a port on the developer's own machine is not a trust boundary. Accepting `http` elsewhere is a deliberate softness for testing on a local network; it is safe for CORS, marked in the console, and feature 21 is told to refuse it.

**CORS headers only** is the honest reading of what CORS is. It protects readers of answers in browsers. Refusing the request as well would look like security while any script outside a browser walks past it, and it would give every future client endpoint a second authorization rule to get wrong. The real difficulty was the preflight, which carries no custom header and so cannot name a project. Allowing every preflight would have been simplest, but then any site could send changing requests with custom headers. Checking the origin against every project keeps the meaning "only registered sites get through the preflight", and the real request is still checked against its own project. That check needs a read across projects, which the project wall forbids to the app login by design. One narrow function that returns web origins only is a smaller opening than exempting the table from the wall, and origins are public addresses in any case. Using the framework's CORS middleware under our own policy provider avoids writing the preflight rules by hand, which is where home made CORS usually goes wrong.

**The signing key from an event** keeps the provisioner's transaction small and keeps Auth's data in Auth. The consumer plus job plus startup repair is the pattern specs 0010 and 0011 already use for work that crosses modules, so it adds nothing new to operate. Its cost is a short moment with no key, which matters to nobody until feature 18, and that spec is told to handle it. The one subtle point is spec 0009's warning that nothing may protect a secret for a deleted project, or a fresh data key appears. `HoldAsync` closes that: the job holds a shared lock on the project row while it works, so a delete either waits or the job finds no project. The same call is the rule for every later module's project jobs, which is why it lives in `Orvano.Contracts`.

**Small calls.** No lookup cache, because a cached "exists" is exactly the stale answer a delete must not leave behind, and a read by primary key is cheap. A limit of 100 platforms, because the origin copy is in memory and an unbounded list is an easy way to bloat it. `project.renamed` over `project.updated`, because a past tense fact is more useful to a subscriber than "something changed". No per platform events when a project is deleted, because `project.deleted` already tells every listener the whole tree is gone.
