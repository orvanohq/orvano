# 0036. Typed models and SDK queries: rationale

## Context

Feature 31 (spec 0032) gave every table a REST API, and the SDKs reach it through the generated `row` service: `orvano.row.list('posts', { filter: 'published.eq.true', sort: '-created_at' })`. That works, but app code writes the Rows API's filter language by hand, gets back `Record<string, unknown>` in TypeScript and `Map<String, Object?>` in Dart, and finds a misspelt column only when the server answers `400`. The design spec promises more: `orvano types --lang dart|ts` generates row types and `db.from('posts').select(...).eq(...)` is fully typed. The private alpha gate (feature 41) needs a todo app built that way through the SDKs.

Several forces shape the answer. The contract is static and committed (spec 0007), so the SDKs cannot know a project's tables at build time; whatever types a project's rows has to be generated per project, from the schema document of spec 0028, and handed to the SDK. The CLI is a Native AOT binary that may reference only `Orvano.Wire` (spec 0031), so a generator inside it cannot share server code. The MCP server (feature 39, built in parallel) needs a `generate_types` tool, so the generator must be callable inside the server too. TypeScript can compute types from string literals; Dart cannot, and Dart's generics are covariant, so a typed Dart API has to carry types through objects, not strings.

Two more forces come from the Rows API itself. Its grammar is strict (no whitespace in `select`, quoting rules in `filter`), and writes target one row ID, never a filter. And a caller may be allowed to create a row it cannot read, in which case the create answers only the ID (spec 0032 AC-4), which a typed return value must not hide.

Without this feature, every Orvano app writes query strings by hand, every schema change breaks apps silently until run time, and agents writing code against Orvano have no way to know a project's row shapes except reading the schema and typing them out.

## Options considered

### Option 1: A server side generator behind `/v1/db/types`, and a hand written builder in each SDK (chosen)

The Database module turns the schema document into a TypeScript or Dart file (`TypeModel`, two writers) and answers it from `GET /v1/db/types?lang=ts|dart` as JSON. `ISchemaTypes` in `Orvano.Contracts` gives the same output to in process callers, such as the MCP tool. The CLI fetches it and prints or writes it. Each SDK gains a builder in its hand written seam that turns chained calls into the Rows API's strings, typed in TypeScript by a `Database` type argument and in Dart by generated table objects.

**Pros**:
- One generator; the CLI, MCP and a later console button can never disagree.
- The route is already reserved (`types` is a reserved table name since spec 0028) and the endpoint is an ordinary contract operation, documented and tested like every other.
- The CLI stays thin and AOT safe: it does one GET and writes text.
- The builder is project independent code, tested once, sitting on the generated `row` service.

**Cons**:
- The output follows the server's version, not the CLI's or the SDK's; an app on an older SDK against a newer server could get types its SDK does not understand (the compatibility table covers it).
- Generating code on the server means a security review of the writers (escaping), since the output runs in developers' apps.

### Option 2: A shared generator in `Orvano.Wire`, run by the CLI locally

The generator lives in the MIT `Orvano.Wire` project. The CLI fetches `schema.get` and generates locally; the server calls the library in process for MCP. The SDK builders are as in Option 1.

**Pros**:
- No new endpoint; the CLI can generate from a saved schema file offline.
- The output follows the CLI's version, which ships with the SDK release.

**Cons**:
- `Orvano.Wire` is defined as wire types (IDs, problems, events); a code generator stretches it and grows every AOT build.
- The CLI must model the whole schema document as wire types, a second model to keep in step with the server's.
- Agents without the CLI (a remote MCP client, a console) still need a server path, which is Option 1 again.

### Option 3: A generator inside the CLI only

The CLI fetches `schema.get` and generates; nothing else can.

**Pros**:
- The smallest change on the server.

**Cons**:
- The MCP tool (39) has no seam: it would copy the generator or shell out to a binary.
- The same second model of the schema as Option 2.

### Option 4: A whole typed client generated per project

`orvano types` emits a full client per project (one class per table with methods), not types for a shared builder.

**Pros**:
- Dart gets method level typing without generics tricks.

**Cons**:
- Every app carries thousands of generated lines that duplicate the SDK's logic, and a bug fix needs every project to regenerate.
- The query language would live in two places, generated and hand written.

## Rationale

Option 1 fits every force at once. The MCP server needs generation inside the server, and the CLI cannot share server code, so the only design where both use one generator puts it in the server and gives the CLI an HTTP path to it. The route was reserved for exactly this in spec 0028, and as a contract operation it gains the access marks, agent rules (`.AllowsAgents`), contract case and docs that every Orvano endpoint has. Options 2 and 3 each need a second model of the schema document on the CLI side, and Option 2 still needs a server path for agents.

The builder belongs in each SDK's hand written seam because it is the same for every project: it maps chained calls to the Rows API's strings, and the per project part is only types. TypeScript can do the typing entirely at compile time from one generated `Database` type, including parsing a `select` string literal, so its rows stay the plain JSON the server sends. Dart cannot parse strings at compile time, and its covariant generics let `eq<V>(Column<R, V>, V)` accept any value, so typed Dart puts the op on the column (`p.published.eq(true)`), where `V` is fixed. Dart keeps the design spec's string API on maps for quick work.

Option 1's main risk, generated code as a supply chain surface, is closed by construction: names match the strict name rule, and enum values pass through escapers and never reach comments, with hostile values tested in both languages. The version skew between server output and SDK is real but small, since the builder's typing contract (`Database`'s `row`, `insert`, `update`, `columns`, `relations`) is fixed by this spec and versioned with the SDKs.
