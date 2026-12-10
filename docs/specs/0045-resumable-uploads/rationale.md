# 0045. Resumable uploads: rationale

## Context

Spec 0041 uploads a file in one `multipart/form-data` request, capped by `Storage:MaxUploadSize` (100 MiB by default), while a bucket may allow files up to `Storage:MaxFileSize` (5 GiB). A phone on a moving train, a laptop on hotel wifi or a browser tab put to sleep loses a long request halfway, and the whole file must be sent again. Feature 44 asks that files above about 10 MB go in chunks over tus and that the SDKs choose the mode and resume after a dropped connection.

What makes this hard is not the protocol but everything the one request upload already guarantees (specs 0041 and 0043): the bucket's rules and the key's scopes, the size and type limits checked on declared and sniffed bytes, the name and metadata rules, the owner rule, the SHA-256, the download headers, the event and audit row written once in the change's transaction, a path on disk built only from IDs, and nothing held in memory or in a database connection while bytes stream. A resumable upload spreads one file over many requests, possibly over hours and over a restart, so each of those guarantees has to hold across requests: rules can change between chunks, two requests can race on one upload, a connection can stop in the middle of a chunk, and an upload can be abandoned with gigabytes on disk.

The upload also needs an owner of its own. Any request that can name an upload could add bytes to it, so an upload must be bound to the caller who made it, and a caller who is not that one must learn nothing about it.

Orvano runs behind its shipped Caddy in Compose, and possibly behind other proxies, so the request sizes and timeouts must work through a proxy that a self hoster does not tune.

## Options considered

### Option 1: Orvano's own tus server in the Storage module, hand written SDK clients

Implement tus 1.0.0 core with `creation`, `termination` and `expiration` as Storage endpoints on both route sets, keep partial bytes behind `IBlobStore`, serialize writers with a lease on the upload row, and finish through the same code as the one request upload. The SDKs get a small tus client behind the generated `file.upload`.

**Pros**:
- Every check, the binding and the finish sit in Orvano's own pipeline and code, tested like the rest.
- Partial bytes go through the blob store seam that S3 (45) implements.
- Standard tus clients still work, since the wire protocol is tus.
- No new dependency in the server or the SDKs.

**Cons**:
- We maintain a protocol implementation and two small clients.
- Optional tus extensions are not there unless we add them.

### Option 2: `tusdotnet` on the server, `tus-js-client` in the TypeScript SDK

Mount `tusdotnet` middleware with a custom store and its event hooks (`OnBeforeCreate`, `OnFileComplete`) for the checks and the finish.

**Pros**:
- A mature implementation with more extensions.
- Less protocol code of our own in the TypeScript SDK.

**Cons**:
- It runs outside the `/v1` endpoint conventions (contract, problems, marks, dry run), so every Orvano rule becomes a hook around a foreign pipeline.
- Its file store is its own; the finish must still copy or move into `IBlobStore` and redo the hash.
- The SDKs gain a dependency (the TypeScript SDK has none today) and Dart has no maintained equivalent, so it gets hand written code anyway.

### Option 3: Orvano's own chunked upload API (not tus)

Plain JSON endpoints: start, put part N, complete, like S3 multipart.

**Pros**:
- Fits the existing conventions with no `HEAD` exception; generated SDK methods.
- Parts could upload in parallel.

**Cons**:
- Fails the scope's "over the tus protocol"; no standard client (Uppy, `tus-js-client`) works.
- Parallel parts need per part storage and a merge step.

## Rationale

Option 1 wins because the forces in Context are about Orvano's guarantees, not about the bytes on the wire. The checks on every chunk, the creator binding, the single outbox finish and the blob store seam all live in Storage code that already exists; a foreign tus pipeline (Option 2) would wrap each of them in a hook and still need hand written Dart code. Option 3 would fit the conventions best but drops tus, and with it every standard client, which the scope asks for.

The protocol itself is small. The core is `HEAD` for the offset, `PATCH` at an offset, and a version header; `creation`, `termination` and `expiration` add `POST`, `DELETE` and an expiry header. The parts that are left out (`checksum`, `concatenation`, `creation-with-upload`, `defer-length`, `OPTIONS` discovery) are optional in tus and unused by default in the common clients. The one convention cost is `HEAD`, which `.Tus()` allows on its endpoints alone.

Within Option 1, three smaller choices carry most of the safety. The row's offset is the truth and is never the full length before the finish, so a lost answer or a crash cannot make a client believe a file exists. A lease column instead of a held lock keeps spec 0041's rule that no connection is held while bytes stream, and lapses on its own when a writer dies. Binding by the server's own actor instead of a bearer URL means a leaked upload URL grants nothing.

## Guest uploads

A guest (no credential) may upload in one request when a bucket's `create` rule allows guests (spec 0043). For resumable uploads a guest has nothing that persists across requests to bind to, other than the upload URL itself, and a URL that grants write access to an unfinished file is a capability that leaks into logs, proxies and browser history. Refusing guests keeps the binding rule simple and absolute; the SDKs already choose one request for a client with no session, so the cost lands only on guests uploading above `Storage:MaxUploadSize`.

## Hashing at the finish

.NET's `IncrementalHash` cannot export its state, so a SHA-256 across requests needs either the process to keep the hash in memory between requests (lost on a restart, wrong on a second replica) or one read of the whole blob at the end. Reading at the end costs about a second per gigabyte on an SSD, once, on the last request, and hashes the bytes as they are stored, which is the stronger statement. The lease is held during that read, and an abort during it leaves the upload one byte short, so the client sends the last byte again.
