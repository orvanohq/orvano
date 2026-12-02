# 0011. Members and roles: rationale

The decision record behind [index.md](index.md). `/develop` builds from `index.md` and skips this file.

## Context

After feature 12, an Orvano instance has exactly one account: the person who claimed it. The design spec promises three roles (Admin for everything including instance settings and members, Developer to build and deploy but not to manage the instance or its people, Viewer to read only) and a Members page in the console. Spec 0010 already built the `projects.members` table with a role column and puts the role on the session body, but it lets any signed in account reach every management endpoint. Until roles are enforced on the server, a second account would hold full power whatever its role says.

Getting a second person in is its own problem. Email sending arrives only with feature 19, so Orvano cannot mail anyone. Whatever path brings a person in must work with no email now and still make sense once email exists. It also crosses two modules: the account (email, password, sessions) belongs to Auth, while the membership and its role belong to Projects, and the project rules forbid one module touching the other's tables or sharing a transaction with it.

Enforcement has to hold for every endpoint that later features add, dozens of them across storage, functions, sites and the AI layer. A rule that depends on each author remembering an opt in will be forgotten once. The console is not a guard: spec 0003 and the design spec say it has no private powers, so anything it hides must also be refused by the API. Removal and demotion must also take effect at once, and the instance must never end up with no admin, since the only recovery then would be editing the database by hand.

The forces: one organization per instance (spec 0005), self hosted with small teams, the console as a static export calling the public API, the outbox rule for every state change, deny by default already in the pipeline (spec 0010), Beta rigor for anything touching access control.

## Options considered

### Option 1: Invite links owned by Auth, a declared role on every endpoint

The admin creates an invitation (email and role); Auth stores a hashed one time token and returns a link once. The invited person opens it, sets a name and password, and Auth makes the account and session in one transaction and announces `invitation.accepted`; Projects adds the member from that event, as it did for the claim. Every management endpoint carries `.RequiresRole(...)`, `.RequiresSession()` or `.AllowAnonymous()`, a convention test fails when one is missing, and the `Authorize` stage compares the caller's role (read fresh each request) with the mark.

**Pros**:
- The admin never sees or sends anyone's password; the person picks their own.
- Works today with no email, and feature 19 only adds "email the link".
- Mirrors the claim flow, so the cross module hop, its idempotent job and the console's "finishing setup" state are already proven.
- The convention test and deny by default make a forgotten role a build failure, not a hole.

**Cons**:
- The link is a bearer secret: whoever opens it first joins with its role.
- The admin has to pass the link on by some other channel (chat, in person).
- A short gap after accept where the new account has no membership yet.

### Option 2: The admin creates the account with a temporary password

The admin enters email, name, role and a temporary password; the account and member are made at once, and the person must change the password on first sign in.

**Pros**:
- Simplest flow: one form, no token table, no accept page.
- The person is a member immediately, with no cross module wait.

**Cons**:
- The admin knows and transmits someone else's password, and a forced change flow (a "must change" flag, a special session state) has to be built anyway.
- Making the account and the member at once means one request writing to both modules, which the module rules forbid in one transaction.
- When email arrives, this path is replaced rather than extended.

### Option 3: ASP.NET Core authorization policies

Use `UseAuthorization` with named policies (`RequireAuthorization("Developer")`) and a claims principal built by `Identify`, instead of checking roles in Orvano's own `Authorize` stage.

**Pros**:
- The standard ASP.NET Core mechanism, familiar to .NET contributors.
- Policies can grow into richer rules later.

**Cons**:
- Spec 0010 deliberately runs deny by default in its own stage and only borrows `IAllowAnonymous` metadata; the middleware's challenge and forbid answers do not produce Orvano's problem+json shape with a stable code and hint without extra handlers.
- Two places would decide access (the stage for CSRF, surfaces and sessions, the middleware for roles), so a request's outcome needs both to be read.
- A policy name is a string per endpoint; the convention test and `x-orvano-role` would still have to be built on top.

### Option 4: Projects owns invitations

Projects stores the invitation and its role; on accept it calls a new Auth contract that makes the account and session.

**Pros**:
- The role lives in one module from invite to member.
- The members page reads invitations and members from one schema.

**Cons**:
- Accept must make an account (Auth) and delete an invitation (Projects) atomically, which needs either a shared transaction across modules (forbidden) or a compensation path when one half fails.
- The token, the password and the session cookie are identity concerns; moving token handling into Projects spreads them over two modules.

## Rationale

Option 1 fits the forces best. With no email yet, a link is the only way to let the person choose their own password, and it is exactly what feature 19 will send, so nothing built now is thrown away. Putting the invitation in Auth keeps every identity secret (setup token, session token, invite token, password) in one module and reuses the claim's proven shape: one Auth transaction, one event, one idempotent Projects job, and a console state that already handles the second in between. Option 2 would have the admin handle passwords and still need a cross module write; Option 4 would need that write too.

For enforcement, the need is "no endpoint added in the next 90 features is ever open by accident". An explicit mark on every endpoint, checked by a test over the built endpoint list and backed by deny by default at runtime, turns forgetting into a failing build. The floor on unsafe methods for viewers adds a second, independent guard for the one promise users care about most ("a viewer cannot change anything"). Doing this inside the existing `Authorize` stage (Option 1) rather than ASP.NET Core policies (Option 3) keeps one place deciding access and keeps every refusal in Orvano's problem shape. Reading the role from the membership on every request (already done by `Identify`) makes changes take effect on the next request with no cache to invalidate. For a removed member that covers every role marked endpoint at once; their own account endpoints keep working for the seconds until the account is deleted.

The cross check found that a membership made from an event is only as safe as the role's source. Carrying the role on `invitation.accepted` would let a replayed event or a retried dead job add back someone who was removed. Holding it as `pending_role` on the account, cleared when the member exists, gives one durable source the job, the startup repair and the session's `access` all read, and a removed account never has one.

Deleting the account on removal follows from one organization per instance: an account with no membership has nothing to do, and leaving it would keep a sign in path open for someone who was removed. The last admin guard with a row lock on the organization is the simplest rule that makes "the instance always has an admin" true under concurrency.

Runner ups for the smaller calls:

- **Role ladder** over a permission set per role: three nested roles are what the design spec describes. Runner up: named permissions, which pay off only with custom roles (after v1).
- **Marks in `Orvano.Infrastructure/Api/Access/`** over leaving `.RequiresSession()` in Auth: every module and the convention test need them. Runner up: a marks project of its own, which the reference rules would need a new row for.
- **Token in the URL fragment** over a path or query segment: browsers never send the fragment, so Caddy, the server and any proxy never log it. Runner up: a query string, which shows up in access logs.
- **Replace on a second invite** over `409` plus a resend endpoint: one action for "send a fresh link", fewer endpoints. Runner up: an explicit `POST /v1/invitations/{id}/renew`.
- **Delete accepted and revoked rows** over status columns: the event and audit rows are the history; a status column would complicate the one per email unique rule. Runner up: an `accepted_at` and `revoked_at` pair with a partial unique index.
- **`SELECT ... FOR UPDATE` on the organization** over a serializable transaction: one row lock, no retry loop. Runner up: `SERIALIZABLE` with a retry on serialization failure.
- **`accept_url` from the server** over the console building it: the CLI and agents get the same link. Runner up: return only `token` and let each client build the URL.
- **Audit log read is admin** over viewer: the log holds other people's emails and IP addresses. Runner up: viewer, as plain reading; feature 16 may revisit with redaction.
- **Confirm only your own role change** over confirming every change: changing others is easy to undo, stepping yourself down is not. Runner up: confirm every change.
