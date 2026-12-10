# 0043. Storage permissions and signed URLs: rationale

## Context

Feature 43 is the second storage feature of M4 (`docs/scope/storage.md`), at the Beta tier because a gap here leaks private files. Its scope says: bucket rules and the owner rule use the same permission engine as the database; private files need a valid session or a signed URL that expires; public buckets serve plain URLs; tests prove one user cannot read another user's private file.

What exists: spec 0041 (feature 42) built buckets and files with one access check, `StorageAccess`, that already speaks the permission engine (`PermissionCaller`, `PermissionRules`), with every bucket's rules empty, so only bypass callers (server keys, project members, agents with `admin`) reach files and the `client` routes already carry `.AllowsGuests()`. Spec 0030 built the rule language, the evaluator proven equal to the compiled RLS policies by a generated equivalence test, and `ICallerDatabase`, which gives every request its `PermissionCaller`. Spec 0032 added the Rows API's closed table check (`TableAccess`). Spec 0042 (feature 49) wired the realtime `storage.{bucket}` channel through `IBucketReadRules`, reloading bucket rules on every `bucket.*` event. Spec 0021 added `IKeyedHash`, an HMAC under a key derived from the master key per purpose. Spec 0024 added `Api:PublicUrl`, the instance's canonical origin.

What has to be decided: where bucket rules live and how they change; how the owner rule applies to uploads, changes and lists (a platform table, not RLS); what `public` grants; the signed URL format, its key and what voids it; how a link reaches the server without headers; and how all of this stays equal across REST, SDKs, links and realtime.

The parent session delegated every decision (design to merge without questions), so each choice below is the recommended pick with its runner up.

## Options considered

### Option 1: Rules on the bucket row, checked in C# with SQL list filtering, HMAC links bound to the blob, one anonymous URL endpoint (chosen)

Four `text[]` rule columns on `storage.buckets`, set through `bucket.create` and `bucket.update` with `set_rules`' validation and merge. `StorageAccess` evaluates them with `PermissionRules`; the list picks an owner filter from the read list. Signed links are `IKeyedHash` HMACs over project, bucket, file, blob and expiry, served with plain links by one anonymous endpoint that carries the project in its path.

**Pros**: no new table, no per project migration, nothing written per link; the evaluator is already proven equal to RLS; realtime needs no change beyond reading real rules; links void themselves on replace and delete.
**Cons**: the owner filter on lists is code, so it needs its own equivalence test; a leaked link cannot be voided alone.

### Option 2: File rows in each project schema under compiled RLS policies

Move `storage.files` into each project schema and compile bucket rules into policies like table rules.

**Pros**: Postgres enforces every read and list.
**Cons**: spec 0041 rejected it for good reasons that still hold (a migration across every project schema per storage change, buckets joined across schemas, a bigger provisioner); it would rewrite feature 42 to gain what one tested `WHERE` gives.

### Option 3: Stored link tokens

Each signed link is a random token in a `storage.links` table with its file, expiry and creator; serving looks it up.

**Pros**: one link can be revoked; links can be listed and audited.
**Cons**: a write and an audit row per sign (a gallery signs dozens), a trim job, an outbox exception or event per link, and a table a database dump turns into working links unless hashed. The revocation it buys is rarely needed when links are short lived and bound to the file version.

### Option 4: `public` as `read: any`

Treat a public bucket as one whose read list includes `any`: guests can list, get and download through the API and plain URLs follow.

**Pros**: one concept fewer; realtime shows public buckets to everyone.
**Cons**: every public bucket becomes a public listing of every file with its owner ID and metadata (an avatars bucket lists all users). A developer who wants that can say `read: ["any"]` explicitly.

## Rationale

Option 1 keeps storage inside rules the codebase already proves. Spec 0041 chose a platform table and one access check precisely so this feature could change `RulesOf` and add filters without reshaping endpoints; the evaluator is the same one the database's policies are proven equal to, and moving `IsClosedTo` and `CanEver` into it makes the closed and refused answers identical for tables and buckets. The only new piece of access logic is the list filter, small enough to prove with a generated equivalence test like spec 0030's.

For links, an HMAC under the existing keyed hash beats a stored token at the Beta tier: nothing in the database can mint a link, nothing is written per sign, and binding the blob ID means a link shares one version of a file and dies with it. The cost is that one leaked link lives until it expires; short default lifetimes and a 7 day cap keep that bounded, and the docs say how to void links. Putting the project in the path is forced by how links are used: an `<img>` tag sends no header. Making that endpoint ignore credentials entirely means a link behaves the same in every context, and a uniform `404` keeps it from becoming a probe.

`public` granting plain URLs only, rather than `read: any`, follows the principle of least surprise for the common case (public avatars, product images) and keeps the read rule the one thing that governs the API and realtime, which is what makes "realtime agrees with REST" a simple statement.

## References

None (no web research was needed: every building block is an existing Orvano spec).
