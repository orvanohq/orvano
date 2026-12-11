# 0051. File column link: a `file` column names one bucket, holds a file ID, answers a link the reading caller may use, and can delete its files with the row

**Date**: 2026-12-10
**Status**: Accepted

## Summary

This spec wires the database's `file` column to storage. A `file` column now names one bucket, and each value is the ID of a file in that bucket (`fil_…`). When you read a row, each file column comes back as a small object with the file's ID and a link: a signed link (a URL that works for a while with no login, spec 0043) when you may read that file, a plain link when the bucket is public, and no link at all when the file is gone or hidden from you. Writing a row checks that the file exists and that you may read it. A column can also say `on_row_delete: "delete"`, so deleting a row deletes its files too, by a background job that checks the bucket's rules for the person who deleted the row.

## Requirements

**User stories**:
- As an app developer, I want a `profiles.avatar` column that points at a file in my `avatars` bucket, so that my rows and files stay linked without a join table of my own.
- As an app user, I want the row I read to hand me a link I can put in an `<img>` tag at once, so that one request fills one screen.
- As an app user, I want a row I can read to never give me a link to a file I may not read, and never a file of another bucket or project, so that file rules mean the same thing however I reach a file.
- As an app developer, I want to choose, per column, that deleting a row deletes its files, so that removing a post does not leave its photos behind.
- As a developer on the console, I want to see and set a file column's bucket and its file values in the table editor, so that I can manage linked data without a script.

**Acceptance criteria**:
- **AC-1**: A `file` column carries `bucket` and `on_row_delete` in the schema document. `add_column` with `type: "file"` must send `bucket` (`^[a-z0-9][a-z0-9_-]{0,62}$`, not `buckets`; `400` `request.validation_failed` entry `required` when left out, `invalid_format` when malformed) and may send `on_row_delete` (`keep` or `delete`, default `keep`; `invalid_value` otherwise). Either on a column of another type is entry `invalid` (as `on_delete` on a non relation is today). The column stays `uuid` with no foreign key: no DDL changes. Both are stored only on file columns (the document writes neither on other columns, `JsonIgnore` when null), so `schema.get` and `table.get` answer them on every file column and leave both out on other columns. A file column made before this feature is read as `on_row_delete: "keep"` with no `bucket` (the schema store fills the default when it loads a document), and answers no `bucket`.
- **AC-2**: The bucket must exist in the project when the migration is planned (dry run or not) and again when it is applied (the Database module asks Storage through `IFileReferences.FindBucketsAsync`, never reading Storage's tables; the planner stays pure and takes the set of existing names as an input; `migration.plan` asks before it plans, and `migration.apply` asks before it opens its tenant transaction and takes the schema lock, so no Storage connection is held under that lock); a missing one is a `422` `db.migration_invalid` entry `bucket_not_found` on `operations[n].bucket`. `alter_column` accepts `bucket` and `on_row_delete` on a file column (`invalid` on any other type) and joins them to the "changes at least one of" list; a value equal to the stored one is `no_change`. These two change only the schema document: the plan has no statement for them, the apply still raises the schema version, writes `migration.applied` and its audit row, and drops the schema cache like any apply. Changing the `bucket` of an existing column adds a `breaking` warning ("every link of this column now resolves in the new bucket; values that name files of the old bucket answer no link"). Turning an existing table's column to `on_row_delete: "delete"` (from `keep`, or by changing `bucket` while it is `delete`) adds a `destructive` warning ("deleting a row of <table> now deletes its <column> file from <bucket>; relation cascades and dropped tables never do") and puts `<table>.<column>` in `confirm`, so an agent cannot apply it (spec 0033); `add_column` and `create_table` add no warning, since no row holds a value yet. A bucket deleted after the check (between plan and apply, or after apply) changes no schema document; the column's links answer none from then on (AC-5), and a bucket created again under the same name answers for the new bucket's files only.
- **AC-3**: A file column's value crosses the wire as the file's ID text (`fil_` and 26 characters, `FileId`): a write accepts that text or `null` (a plain UUID or any other text is `400` `request.validation_failed` entry `invalid_value` on the column, `rows[i].<column>` in a bulk insert), and the column stores its UUID. Filters on a file column take `fil_` IDs with `eq`, `neq`, `in` and `is_null` (a range on a file ID means nothing, so `gt`, `gte`, `lt` and `lte` are refused like on `owner_id`); a sort on a file column and its cursor carry the `fil_` text. Every other rule of spec 0032, AC-3 for `file` (nullable unless `required`, no default) stays.
- **AC-4**: A write checks every non null file value it sends (`row.create`, `row.update`, `row.bulk_insert`, their `table_row.*` twins and each create or update step of `transaction.run`) before its insert or update runs: the value must name a file that exists in the project, in the column's bucket, and, for a caller under rules, one that `StorageAccess.CanRead` allows that caller (Storage decides, through `IFileReferences.FindReadableAsync`, one call per bucket per statement with the distinct IDs). Otherwise the answer is `422` `db.file_not_found` with one field error `not_found` per value (`<column>`, or `rows[i].<column>`), and nothing is written. A missing file, a hidden file, a file of another bucket and a file of another project answer exactly alike. A column with no `bucket` (made before this feature) refuses every non null value the same way, with the same field error; only the code's catalog hint mentions setting the bucket. Values the body does not send are not checked again (as relations, spec 0032 AC-15). The check reads Storage in its own short read transaction on a second pooled connection while the tenant transaction stays open (at most one at a time per request, never under a lock Storage takes), so a file deleted after the check and before the row commits leaves a dangling value (AC-5), never a refusal of the delete.
- **AC-5**: Every row the Rows API answers (list, get, create, update, bulk insert, on both route sets), every row a `transaction.run` step answers, and every relation expansion of spec 0032 AC-14 answer each selected file column as `null` (an empty value) or a `FileLink` object `{"id": "fil_…", "url": <string or null>, "expires_at": <string or null>}`, decided by Storage (`IFileReferences.LinkAsync`, one call per bucket per answer) for the reading caller:
  1. the file does not exist in the project and the column's bucket (deleted, another bucket, another project, a column with no bucket): `url` and `expires_at` are `null`;
  2. else, the bucket is `public`: the plain URL `<Api:PublicUrl>/v1/storage/files/<project id>/<bucket>/<file id>` (spec 0043, AC-12) and `expires_at: null`;
  3. else, the caller bypasses rules or `StorageAccess.CanRead(caller, bucket, file owner)` allows it: a `v1` signed link (spec 0043, AC-11) and its `expires_at` (UTC, six fraction digits, as `file.sign_url` writes its `expires_at`; the instant is a whole second);
  4. else `url` and `expires_at` are `null`, exactly as in case 1.
  `id` is always the stored value, which the caller may already read as part of the row. Rows a caller may not read never reach this step (spec 0030), so a link needs both the table's read rule and the bucket's (a public bucket's plain URL needs only the table's, because spec 0043 makes a public file readable by anyone with its ID). The decoration runs once the engine's work is done, before the commit, in Storage's own short read (the request's tenant transaction stays open meanwhile, as for the write check of AC-4); a dry run decorates like a real run, and a failed request answers no rows. Only answered rows are decorated: the extra row a list reads to learn whether a next page exists gets no link.
- **AC-6**: A signed row link expires at `ceil((now + Storage:RowLinks:Lifetime) / Storage:RowLinks:Step) × Step` in whole Unix seconds, so every read of the same file by the same project within one step gets the same URL (an `<img>` stays cached) and every link lives at least `Lifetime` and at most `Lifetime + Step`. It is built by Storage's `SignedLinks` from the file's stored project, bucket name, file ID and current blob, so it equals what `file.sign_url` signs for that `expires`, `file.serve` serves it, and replacing or deleting the file or rotating the master key voids it. No transform is part of a row link.
- **AC-7**: Links are minted only for answers. `db.row.created`, `db.row.updated` and `db.row.deleted` payloads, their audit diffs, realtime row frames and resume replays (spec 0042, 0046), the live event inspector (spec 0050) and the cursor carry each file column as its `fil_` ID text, never a link. A realtime equality filter on a file column takes a `fil_` ID (`RowFilter`). `RowFilter` compares file values by their UUID, so an event stored before this feature (plain UUID text) still matches a `fil_` filter. Minting writes nothing: no event, no audit row. An idempotent replay answers the stored first answer, links included (as `file.sign_url` replays its link): a replayed link may have expired, and it stays a bearer link for its lifetime like every signed link.
- **AC-8**: When Storage cannot answer a link call (a database error or timeout in `LinkAsync`), each file column of that call answers `url: null` and `expires_at: null`, the request still succeeds, a warning is logged (project, bucket and the error type, never a file ID or URL), and `orvano.storage.row_links` counts outcome `failed`. A failure in the write check of AC-4 fails the write.
- **AC-9**: A row delete (`row.delete`, `table_row.delete`, and each delete step of `transaction.run`) of a table with at least one `on_row_delete: "delete"` column whose value in the deleted row is not `null` queues exactly one `storage.delete_row_files` job in the delete's own transaction (through `IFileReferences.QueueDeleteAsync`, inside `RunAsPlatformAsync` beside the outbox and audit writes), carrying the project, the table, the row ID, the distinct `(bucket, file ID)` pairs and the caller (`RulesCaller`: kind, user ID, labels and bypass, as `ICallerDatabase.Caller` had them; a guest queues `Guest`, an agent its own facts). The queue writes a `core.jobs` row and no event of its own: it is part of the delete's change, whose `db.row.deleted` event and audit row ride in the same transaction (as `IAuthEmails.QueueAsync` does). No dedupe key: each committed delete queues one job. Nothing is queued when the delete fails, is refused, rolls back or is a dry run. Updates never delete files, nor do `drop_column`, `drop_table`, a relation's `cascade` or `set_null` on child rows (spec 0032 AC-7: Postgres runs those and writes no event), or project deletion (Storage's own cleanup removes every file). The Rows API deletes one row per call or step, so there is no bulk case.
- **AC-10**: The job runs as `system` and reads the project's organization from `IProjectDirectory.FindAsync` for its events. In one Storage transaction (the app login with the project wall set, as Storage's other jobs) it calls `IProjectDirectory.HoldAsync` first (a project gone or being deleted ends the job with nothing done), then locks the named buckets `FOR SHARE` in name order and the named files `FOR UPDATE` in ID order (the same order every time, so two jobs never deadlock; a deadlock with another writer rolls back and retries like any failure), and deletes a file only when it still exists in that bucket and the job's caller may delete it now: a bypass caller always; a caller under rules only when `StorageAccess.CanRead` and `CanDelete` allow it for the file's current owner and the bucket's current rules. Every other file is kept. Each deleted file goes the same way `file.delete` goes (spec 0041 AC-14): the row is removed, `storage.file.deleted` is written with its audit row (actor `system`, as every job's change), and the blob is queued on `storage.delete_blobs`. The caller facts are those of the delete, never widened: a user who lost a label since keeps it here, but the bucket's rules and owners are read when the job runs. A failure anywhere rolls the whole job back and it runs again with the queue's default retries (at least once, spec 0008); files already gone are skipped, so a rerun deletes the rest and never fails on them. A bucket that no longer exists is skipped.
- **AC-11**: Isolation, over HTTP with real access tokens and server keys (the Beta suite): in one project, users A and B, a bucket `private` with `read`, `update` and `delete` `["owner"]` and `create` `["users"]`, a public bucket `public`, and a table `posts` with read `["users"]`, create, update and delete `["owner"]` and file columns `photo` (bucket `private`, `on_row_delete: "delete"`) and `cover` (bucket `public`). A's post with A's file answers A a link that downloads with no credential, and answers B `photo.url: null` (A's private file) while `cover.url` is the plain public link for both. B cannot write A's private file ID, a file of another bucket, a file of another project, or a made up `fil_` ID into B's own post (`422` `db.file_not_found`, all alike). A guest and an agent without `admin` follow the same rules. A link from a row read is refused by `file.serve` after the file is replaced or deleted. A second project's row that holds this project's file UUID (planted with raw SQL) answers `url: null`. A bucket with `read: ["users"]` gives B a link to A's file through the row, and a public bucket gives anyone a plain link, as `file.sign_url` and `file.serve` would.
- **AC-12**: Delete under rules (the Beta suite): A deletes A's post and A's photo is deleted by the job, with `storage.file.deleted` and its audit row. A post of A that holds a file of B (written by a server key) keeps B's file when A deletes the post, and a key deleting the same kind of post deletes it. A bucket whose `delete` rule is empty keeps every file a user's row delete names. A failure injected after the first of two files rolls back the job, both files remain, and the rerun deletes both. A row delete whose transaction fails after the queue call (a later step of `transaction.run`), a refused delete and a dry run queue nothing. A file named by two columns of the row is deleted once.
- **AC-13**: Errors: `db.file_not_found` (`422`) joins the catalog with a description and a hint ("Upload the file to the column's bucket first, or send a file ID you may read."); `row.create`, `row.update`, `row.bulk_insert`, their twins and `transaction.run` list it. `transaction.run` maps it to its step as it maps `db.relation_not_found` (spec 0038), field `steps[i].<column>`, and the whole transaction rolls back. The migration endpoints answer `bucket_not_found` inside `db.migration_invalid`.
- **AC-14**: `Orvano.Contracts` gains `IFileReferences` (`FindBucketsAsync`, `FindReadableAsync`, `LinkAsync`, `QueueDeleteAsync`) and `RulesCaller` (the caller facts `StorageAccess` needs, made from and turned back into `PermissionCaller` by `Orvano.Infrastructure`), with XML docs. The Storage module implements it with `StorageAccess` and `SignedLinks`; the Database module calls it and never names a `storage` table (an architecture test pins that no Database file names `storage.`).
- **AC-15**: Typed models (spec 0036): `orvano-types.ts` declares `export type OrvanoFileLink = { id: string; url: string | null; expires_at: string | null };` beside `Json` (still no import) when the schema has at least one file column, and leaves it out otherwise, so a project without file columns keeps the file it had (its committed types stay equal, spec 0036 AC-16; amended during the CI run), a file column's `row` member is `OrvanoFileLink` (with `| null` when nullable), and its `insert` and `update` members stay `string`; the `columns` kind stays `"file"`. `orvano_types.dart` types a file column's row field as `OrvanoFileLink` from `package:orvano` (a hand written class: `id`, `url`, `expiresAt`, `fromJson`, `==`, `hashCode`, and `RowJson.fileLink`/`fileLinkOrNull`), and its write fields as `String`. `TypeNames` reserves `OrvanoFileLink`. A row read and written back sends `photo.id`. Realtime row frames stay the untyped row JSON of spec 0048, where a file column is its `fil_` text; the docs say so. The TypeScript `orvano` package exports the `OrvanoFileLink` type too. The type goldens change; `TypesHeader.Format` stays 1 (the layout of the file is the same).
- **AC-16**: The contract's `MigrationOperation` gains `bucket` and `on_row_delete`, and the column answer of `schema.get` and `table.get` gains both (optional); the row operations' descriptions and the MCP descriptions of `plan_migration`, `query_rows` and `insert_rows` say what a file column takes and answers. `contract export --check` and `generate --check` pass with the SDKs regenerated. No operation is added.
- **AC-17**: The console (spec 0037's table editor and spec 0034's schema pages): a file cell shows the file ID and, when `url` is set, an "Open" link (a new tab, `rel="noopener noreferrer"`); editing a file cell takes a `fil_` ID; the add column form for a file column asks for the bucket (a select filled from `bucket.list`) and `on_row_delete`; the alter form can change both; the row delete dialog of a table with a `delete` column says its files are deleted too. Each screen passes the axe check (WCAG AA) in its Playwright test.
- **AC-18**: Settings under `Storage:RowLinks:` (`StorageOptions`, `ValidateOnStart`): `Lifetime` (1 minute to `Storage:SignedUrls:MaxLifetime`, default 1 hour) and `Step` (1 second to 1 hour, default 5 minutes), with `Lifetime + Step` at most `Storage:SignedUrls:MaxLifetime` (startup names both settings otherwise).
- **AC-19**: The meter `Orvano.Storage` gains `orvano.storage.row_links` (counter by outcome: `signed`, `public`, `none`, `failed`) and `orvano.storage.row_files.deleted` (counter by outcome: `deleted`, `kept`).
- **AC-20**: The docs site gains `/docs/storage/file-columns/` after "Transform images" (adding a file column, the bucket it names, what a row answers and when `url` is `null`, how long a link lives and why it repeats, `on_row_delete` and what it never does, the two rule sets a link needs) with one compiled TypeScript sample `file-column.ts` (a signed in user uploads a file, writes a row with its ID, reads the row and uses `photo.url`); `/docs/database/rows/` points file columns at it; the sidebar test is updated.

## Decision

**Chosen option**: Option 1: the column keeps the file's UUID and the schema document names the column's bucket; Storage answers every file question through one `Orvano.Contracts` interface with the request's caller, so the row answer carries a link only when `StorageAccess` allows that caller (or the bucket is public), and the opt in row delete queues a Storage job in the delete's own transaction that checks the bucket's rules again when it runs.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dart-add-unit-test` (`dart-lang/skills`, `.claude/skills/dart-add-unit-test/`) · `playwright-best-practices` (`.claude/skills/playwright-best-practices/`)

Calls made here (each with its runner up):
- **The bucket lives on the column, by name, in the schema document.** One column, one bucket: the write check, the link and the delete all know where to look without a second ID in each value, and bucket names never change (spec 0041). Runner up: store `bucket/file` in each value, which lets one column mix buckets and makes every filter and index two part.
- **The value is the file's UUID; the wire text is `fil_…`.** The column stays `uuid` (no DDL, no data change); the typed ID makes a file value unmistakable in filters and events. Runner up: keep the plain UUID text of spec 0032, which reads like any relation.
- **No foreign key across modules.** Files live in `storage.files`, behind the platform wall; a tenant role holds no right there, and one transaction never spans two modules. A dangling value is a defined state (no link) instead. Runner up: a trigger or foreign key into `storage`, which breaks the module wall and the project's own roles.
- **The link obeys the reading caller, decided by Storage.** Reading a row proves only the table's rule; the file has its own. `IFileReferences.LinkAsync` takes the caller's facts and runs `StorageAccess`, the one place storage decides. Runner up: a link for anyone who can read the row, which lets a `read: ["users"]` table publish every private file it names.
- **The link is a `v1` signed URL with a stepped expiry**, so it works in `<img>` with no header, repeats within a step (browser caching works), and dies on replace, delete or key rotation like every signed link. Runner up: a fresh expiry per read, which changes the URL on every request and defeats caching.
- **Missing and hidden look alike** (`url: null`), so a row never tells a caller whether a file they may not read exists. Runner up: `"hidden"` versus `"missing"`, which probes private files.
- **The row answer carries the link by default**; events, realtime and cursors carry only the ID. A link is minted for one caller at one time, so it never goes into an event that other callers or webhooks receive. Runner up: an opt in `select` expansion `photo(url)`, which keeps the plain string but leaves the default read without a link.
- **Writes check the file like relations check their row**: it must exist and, under rules, be readable. That stops a caller from attaching a file it cannot see (and from deleting it later through `on_row_delete`). Runner up: existence only, which lets a user attach another user's private file ID to their own row.
- **The write check runs in Storage's own short transaction**, not inside the tenant transaction, and takes no lock. The window between check and commit can leave a dangling value, which AC-5 already answers. Runner up: lock the file rows in the row's transaction, which spans two modules in one transaction.
- **Row delete deletes files through a job queued in the delete's transaction**, like `IAuthEmails.QueueAsync`: the row and the promise to delete commit together, and the job decides with the caller's facts and the rules and owners of when it runs. Runner up: delete the files inside the request after the commit, which loses them on a crash; or a `db.row.deleted` consumer, which does not know the caller.
- **Files the caller may not delete are kept, silently.** The row delete is what the caller asked for; the bucket's rules decide the files. Refusing the row delete would make a hidden file block it and tell the caller it exists. Runner up: `403` on the row delete.
- **Only row deletes delete files.** Replacing a value, dropping a column or table, a relation cascade and project deletion never do: the first is a common accident, the others write no row events, and Storage's own cleanup covers the last. Runner up: also delete the old file on update, which deletes a file another row may still name.
- **Turning `on_row_delete` to `delete` on an existing table is destructive in a plan** (`destructive` warning, `<table>.<column>` in `confirm`): from then on an ordinary row delete removes files, which is data loss the project already guards with "an agent never applies a destructive plan". A new column or table with `delete` holds no values yet and warns nothing. Changing a column's `bucket` warns `breaking`. Runner up: no warning, since the deleting caller's rights still decide, which lets an agent quietly arm file deletion.
- **Errors**: one new code, `db.file_not_found` (`422`), beside `db.relation_not_found`; the plan check reuses `db.migration_invalid` with the entry `bucket_not_found`. Runner up: reuse `db.relation_not_found`, whose hint talks about rows.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Storage, Database link | A `file` column names one bucket; a row answers a `FileLink`; `on_row_delete: "delete"` deletes a deleted row's files under the bucket's rules |
| Spec 0028, AC-4 and *Handed to later specs* row M4 | Done: a `file` column is still `uuid` with no foreign key, and now carries `bucket` and `on_row_delete` in the schema document |
| Spec 0032, AC-3 (the `file` row of the table), AC-10 | A file value is `fil_` text on write and in filters, and a `FileLink` object in answers (AC-5 here); events keep the text |
| Spec 0036, AC-4 and AC-5 | File columns' row types are `OrvanoFileLink`; `OrvanoFileLink` is reserved |
| Spec 0041, *Handed to later specs* row 47 | Done: the link comes from `IFileReferences.LinkAsync` (Storage's own decision), not from a `file.get` call |
| Spec 0042, `RowFilter` | An equality filter on a file column takes a `fil_` ID |
| `AGENTS.md` (root) | A rule line: a row's file link is decided only by Storage through `IFileReferences`, and a row delete's files only by the `storage.delete_row_files` job. No new outbox exception |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Contracts/IFileReferences.cs`, `RulesCaller.cs` | The interface and the caller facts |
| `server/src/Orvano.Infrastructure/Permissions/` | `PermissionCaller.ToRulesCaller()` and `PermissionCaller.From(RulesCaller)` |
| `server/src/Modules/Orvano.Modules.Database/Schema/` | `ColumnModel.Bucket`, `ColumnModel.OnRowDelete`, `OnRowDelete` names, the column answer |
| `server/src/Modules/Orvano.Modules.Database/Changes/` | Operation fields, validator, planner (`alter_column` document only changes, the `breaking` warning), the bucket check at plan and apply |
| `server/src/Modules/Orvano.Modules.Database/Rows/` | `fil_` values and filters (`RowValues`, `RowQuery`), the write check (`RowEngine.CheckFilesAsync`), the queue on delete, `RowLinks` (the answer decoration the row endpoints and `TransactionRunner` call after the engine) |
| `server/src/Modules/Orvano.Modules.Database/Types/` | `OrvanoFileLink` in both writers, `TypeNames` |
| `server/src/Modules/Orvano.Modules.Storage/References/` | `FileReferences` (behind `IFileReferences`), `RowLinkExpiry`, `DeleteRowFilesJob` |
| `server/src/Modules/Orvano.Modules.Storage/Files/FileDeletion.cs` | The delete path shared by `file.delete` and the job |
| `server/src/Modules/Orvano.Modules.Realtime/Channels/RowFilter.cs` | `fil_` equality values |
| `sdks/ts/orvano/src/`, `sdks/dart/orvano/lib/src/` | `OrvanoFileLink` (TypeScript type; Dart class and `RowJson` readers); regenerated SDKs |
| `console/src/database/` | Cell, editor, column forms and the delete dialog |
| `website/src/content/docs/docs/storage/file-columns.mdx`, `website/samples/file-column.ts` | The page and its sample |

### Data model

No new table and no tenant DDL. The schema document's column gains two fields:

```
db_meta.schemas.document → tables[].columns[]
  bucket          string or null   file columns only; a bucket name of the project (checked at plan and apply)
  on_row_delete   "keep" | "delete" file columns only; default "keep"

<project schema>.<table>.<file column>   uuid NULL or NOT NULL, no foreign key (unchanged)

core.jobs: storage.delete_row_files
  { project_id, table, row_id, files: [{ bucket, file_id }], caller: { kind, user_id, labels, bypass } }
```

Relationships: a file column names one bucket by name (N:1); each value names at most one file of it (N:1, not enforced: a value may dangle). One file may be named by many rows; `on_row_delete: "delete"` deletes it with the first of them.

### Contracts

```csharp
public interface IFileReferences
{
    Task<IReadOnlySet<string>> FindBucketsAsync(ProjectId project, IReadOnlyCollection<string> names, CancellationToken ct);
    Task<IReadOnlySet<FileId>> FindReadableAsync(ProjectId project, RulesCaller caller, string bucket, IReadOnlyCollection<FileId> files, CancellationToken ct);
    Task<IReadOnlyDictionary<FileId, FileLink>> LinkAsync(ProjectId project, RulesCaller caller, string bucket, IReadOnlyCollection<FileId> files, CancellationToken ct);
    Task QueueDeleteAsync(DbConnection connection, DbTransaction transaction, RowFilesDeletion deletion, CancellationToken ct);
}
public sealed record RulesCaller(RulesCallerKind Kind, UserId? UserId, IReadOnlyList<string> Labels, bool Bypass);
public sealed record FileLink(FileId Id, string? Url, DateTimeOffset? ExpiresAt);
public sealed record RowFile(string Bucket, FileId FileId);
public sealed record RowFilesDeletion(ProjectId ProjectId, string Table, Guid RowId, IReadOnlyList<RowFile> Files, RulesCaller Caller);
```

`FindReadableAsync` and `LinkAsync` read `storage.buckets` and `storage.files` in one short Storage transaction under the project wall (`StorageSql`), by bucket name and `id = ANY(...)`, with the IDs made distinct and read 1,000 at a time; `LinkAsync` answers an entry for every asked ID and throws when Storage cannot answer, which the caller turns into AC-8. `RulesCallerKind` mirrors `CallerKind` one to one; a unit test pins the mapping both ways. The job's payload is serialized by Storage's own JSON context. `QueueDeleteAsync` only enqueues the job on the caller's connection (`core.jobs`), as `IAuthEmails.QueueAsync` does.

### Flows

**Write** (create, update, bulk, transaction step): `RowBody` parses `fil_` values → `RowEngine.CheckRelationsAsync` → `RowEngine.CheckFilesAsync` (per file column with a sent non null value: group by the column's bucket, one `FindReadableAsync` per bucket with the distinct IDs, collect `not_found` field errors, throw `db.file_not_found`) → insert or update → events with `fil_` text.

**Answer** (after the engine returns, before the commit): `RowLinks.DecorateAsync(context, selection, rows)` gathers each answered file column's IDs (and those inside relation expansions, with the target table's column buckets), calls `LinkAsync` once per bucket, and replaces each `fil_` text with its `FileLink` object; a failed call falls back per AC-8.

**Delete**: `RowEngine.DeleteAsync` deletes and reads the old row → writes `db.row.deleted` and its audit row → when the table has `delete` columns with values, `IFileReferences.QueueDeleteAsync` in the same `RunAsPlatformAsync` → commit (or rollback, which drops the job too). The job: `HoldAsync`, one transaction, lock buckets `FOR SHARE` and files `FOR UPDATE`, check, delete through `FileChanges`' shared delete, commit through `ChangeCommitter`.

### API surface

No new endpoint. Changed shapes:

| Operation | Change |
|---|---|
| `migration.plan` (and `table.plan_rules` unaffected) | `add_column`, `create_table` columns and `alter_column` take `bucket` and `on_row_delete` on file columns; `422` entry `bucket_not_found` |
| `migration.apply` | Checks the buckets again (`bucket_not_found`) |
| `schema.get`, `table.get` | File columns answer `bucket` and `on_row_delete` |
| `row.*`, `table_row.*`, `transaction.run` | File values `fil_` on write and in filters; `FileLink` in answers; `422` `db.file_not_found` on writes |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| write check | the column's bucket | the schema document read in the request's transaction (`ColumnModel.Bucket`) |
| write check | caller | `ICallerDatabase.Caller` → `RulesCaller` |
| write check | project | `RowContext.Project` |
| answer | `FileLink.id` | the stored UUID as `fil_` text |
| answer | `url` (public) | `PublicUrl.Origin` (`Api:PublicUrl`) + project ID + the stored bucket name + file ID |
| answer | `url` (signed) | `SignedLinks` over the stored project, bucket name, file ID, the file's current `blob_id` and `expires` |
| answer | `expires_at` | AC-6 from `TimeProvider` now and `Storage:RowLinks:Lifetime` and `Step` |
| answer | readable or not | `StorageAccess.CanRead(PermissionCaller.From(caller), bucket, files.owner_id)`; bypass when `RulesCaller.Bypass` |
| delete | which files | the deleted row's values (from `RETURNING`) for columns with `on_row_delete: "delete"` |
| job | may delete | the job's `caller`, the bucket's rules and the file's `owner_id` at the time the job runs |
| job | event actor | `system` (the job runner's tenant context) |
| plan, apply | bucket exists | `FindBucketsAsync` with the names the operations send |

### Key invariants

- A row answer holds a working link to a private file only when `StorageAccess.CanRead` allows that reading caller at the time of the read; a link names one project, one bucket, one file and its current bytes.
- An event, an audit row, a realtime frame or a log line never holds a link.
- The Database module never reads or writes a `storage` table; Storage never reads a tenant table.
- A file is deleted because of a row only by the job, only for a caller who may delete it then, and only once a row delete committed.
- A missing file and a hidden file answer the same on read and on write.

### Security model

- Two rule sets, both required: the table's read rule decides whether the row (and the file ID in it) reaches the caller; the bucket's read rule decides whether a link does. `set_rules` and the bucket's `rules` stay independent; neither copies the other, and a `set_rules` plan does not mention file columns.
- Bypass callers (server keys, members on the twins, agents with `admin`) get links for every existing file, as `file.sign_url` gives them.
- Public buckets answer their plain URL to every reader of the row, whatever the bucket's read rule says: spec 0043 already makes a public file readable by anyone with its ID, and `publicFileUrl` builds the same URL from it.
- Agents get links like any caller of their kind (under rules without `admin`, bypass with it), so an MCP `query_rows` result can hold short lived bearer URLs, as `file.sign_url` through MCP already can. The links are the same for every caller in one step (they are bearer links, not caller bound); every row answer is `Cache-Control: no-store`.
- A delete of a bucket does not warn about the columns naming it; their links answer none, and plan time checks protect only the operation being planned.
- Cross project and cross bucket values never resolve: every Storage read is under the request's project wall and filtered by the column's bucket.
- The delete job runs as `system` with the original caller's facts and the rules of when it runs; a stored `bypass: false` caller is never widened. `CanDelete` already requires read (spec 0043), so the job asks only `CanDelete`.
- The decision must equal `file.sign_url`'s for the same caller and file: a closed bucket (spec 0043 `IsClosedTo`) and `CanRead` both apply; a parity test compares the two for every caller kind.
- Signed links follow spec 0043: they never reach a log, and a link's lifetime is capped by `SignedUrls:MaxLifetime`.

### Configuration required

- `Storage:RowLinks:Lifetime` (default 1 hour) and `Storage:RowLinks:Step` (default 5 minutes), AC-18. No Compose variable.

### Observability

`orvano.storage.row_links` and `orvano.storage.row_files.deleted` (AC-19). Logs: a failed link call (warning, AC-8), the job's counts per run (information: deleted and kept, no IDs).

### Critical test scenarios

- Plans: a file column without `bucket`, with a malformed or missing bucket, `on_row_delete` on a text column, `alter_column` of both fields, the `breaking` warning, the `destructive` warning and `confirm` when turning on `delete` (and an agent refused), a bucket deleted between plan and apply, a document stored before this feature (AC-1, AC-2).
- Values: `fil_` accepted, a UUID refused, filters and cursors with `fil_`, events carry text (AC-3, AC-7).
- Write check: missing, hidden, other bucket, other project, made up ID, bulk field names, a column with no bucket, a transaction step (AC-4, AC-13).
- Answers: each of the four cases on list, get, create, update, bulk, both twins, a transaction step and a relation expansion; the link downloads through `file.serve`; the same URL within a step and a new one after it (with a manual clock); a link voided by replace (AC-5, AC-6).
- A failing link call answers `url: null` (AC-8).
- The isolation and delete suites (AC-11, AC-12), including the injected failure halfway and the rerun (AC-10).
- Types goldens, SDK `OrvanoFileLink` unit tests, console Playwright and axe tests, the docs sidebar (AC-15 to AC-17, AC-20).
- Settings validation (AC-18) and meters (AC-19).

## Build plan

1. The thread: `IFileReferences` and `RulesCaller` with Storage's `FileReferences` (buckets, readable, links with the stepped expiry), the settings; `bucket` and `on_row_delete` in operations, validator, planner and the schema answer with the bucket check at plan and apply; `fil_` values and filters; the write check and `db.file_not_found`; `RowLinks` on every Rows API answer; one end to end test from plan to a working link; contract export, satisfies **AC-1** to **AC-7**, **AC-13**, **AC-14**, **AC-18**
2. Links everywhere and failure: transaction step answers, relation expansions, the realtime `RowFilter`, the fallback of AC-8, the meters, satisfies **AC-5**, **AC-7**, **AC-8**, **AC-19**
3. Row delete: the queue in `RowEngine.DeleteAsync`, the `storage.delete_row_files` job on `FileChanges`' shared delete, the injected failure tests, satisfies **AC-9**, **AC-10**, **AC-12**
4. The isolation suite over HTTP and the SDK, satisfies **AC-11**
5. Surfaces: typed models in both writers, the SDKs' `OrvanoFileLink`, regenerated SDKs, MCP and operation descriptions, the console cells and forms with Playwright and axe, satisfies **AC-15** to **AC-17**
6. Close: the docs page and sample, the sidebar test, AGENTS lines, satisfies **AC-20**

## Consequences

**Positive**:
- A row is enough to show its images: the link comes with it, and private files stay private through it.
- Files can belong to rows, and go with them, without a server of the app's own.
- The Database module still knows nothing of Storage's tables; Storage still makes every file decision.

**Negative / tradeoffs**:
- A file value can dangle (a file deleted after the row was written); it answers no link instead of failing.
- Each answer with file columns costs one Storage read per bucket; a page of 200 rows with one file column is one extra query.
- A row link is a `v1` signed link without a transform; a thumbnail needs `file.sign_url` with transform parameters, or a public bucket's plain URL with `?w=`.
- Replacing a file value leaves the old file in place; the app deletes it with `file.delete` when it should go.
- Files deleted by the job carry the actor `system`; the `db.row.deleted` audit row before them names the caller.

**Neutral**:
- File values change from plain UUID text to `fil_` text on the wire (pre v1, no released SDK depended on them).
- Realtime and webhooks see file IDs only; a subscriber that needs a link reads the row.

## Follow-up

None: every surface this feature touches is in the build plan.
