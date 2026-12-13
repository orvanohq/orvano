# 0069. MCP resources and prompts: rationale

## Context

The design spec (`docs/design/spec.md`, "MCP server") names four resources and four prompts for `/mcp`, and a `search_docs` tool in the Discover group. Feature 77 (`docs/scope/ai.md`) must make them work in a real MCP client and make `search_docs` return useful pages.

Forces at play:
- **The API is the wall.** Root `AGENTS.md` holds that `/mcp` is reached only by agent tokens and that a tool runs through the `/v1` pipeline in process, never a second code path. Resources and prompts read project data too, so the same must hold for them: the token's scopes, its issuer's live role, the project wall and the rate limit.
- **No secret reaches a model.** Spec 0067 made every tool answer free of secret values. A resource or a prompt that embeds project state could pull in what a tool never shows.
- **Self hosted and offline.** The server runs on a user's own machine, possibly without internet, and a user may run an older release than the public docs describe. Docs an agent reads must match the server it talks to.
- **`orvano.json` does not exist yet.** The design spec says `orvano://project/config` is "the current `orvano.json`", but config as code is feature 66, still planned, so there is no file format to answer.
- **`orvano://events` is ambiguous.** It could be the event catalog or a live feed of the project's events. A live feed already exists for people only: the realtime inspector (spec 0050), which reads past every table and bucket rule and is kept off agents on purpose.
- **MCP clients differ.** Some clients let the model read resources by itself, some only let the person attach them, and some ignore resources and prompts entirely. Tools work everywhere.
- **Feature 78 comes next.** `orvano mcp` serves the same surface over stdio from the CLI; whatever the server serves, the CLI must be able to serve the same way, which is why tool shapes already live in `Orvano.Wire`.
- **The docs are MDX.** 71 pages in `website/src/content/docs/docs/`, with three components that pull code from `website/samples/` and `runtimes/*/template/`, and one that renders the error catalog.

## Options considered

### Where the docs come from

**Option 1: embed the website's `.mdx` in the server build and convert in C#** (chosen). `Orvano.Modules.Ai` embeds the pages, samples and starter files; `MdxConverter` turns each into Markdown once.
- Pros: always the server's own version; works offline; no generated file to keep in step; every page becomes part of the .NET tests.
- Cons: a small MDX converter to maintain; the server build reads files outside `server/`; a docs edit rebuilds the server.

**Option 2: a Node step writes a docs pack (JSON) that is committed**, checked for drift like `contract/`.
- Pros: the converter can use the real MDX parser; the server only reads JSON.
- Cons: another generated artefact and drift check; contributors must run one more command after every docs edit; two toolchains for one feature.

**Option 3: fetch from `orvano.dev` at runtime.**
- Pros: no build change; always the newest docs.
- Cons: needs internet from the server (and an outbound call our guard would have to allow); describes the newest release, not the one running; the site is not live yet.

**Option 4: wait for feature 91 (machine readable docs, `llms.txt`).**
- Pros: one docs output for everything.
- Cons: feature 91 is in M9; feature 77 cannot meet its done line without docs.

### How to search

**Option 1: BM25 over sections, in memory** (chosen).
- Pros: no table, model or outside call; fast; ranks by section so a hit points at the right part of a page; testable with a golden set.
- Cons: word matching only; synonyms the docs do not use miss.

**Option 2: Postgres full text search** over a docs table filled at startup.
- Pros: a proven ranker, stemming per language.
- Cons: a schema, a migration and a startup fill for static text; per instance rows of data every instance shares; still word matching.

**Option 3: embeddings.**
- Pros: matches meaning.
- Cons: needs a model at build or run time, and a self hosted server has none; heavy for 71 pages.

### What `orvano://project/config` answers

**Option 1: a preview snapshot from in process reads** (chosen), in the sections `orvano.json` will declare.
- Pros: useful today; every section is a read the agent could make with a tool, so it is no wider than the API; feature 66 has a concrete shape to align with.
- Cons: a shape that may change; up to 10 requests per read.

**Option 2: one new `project.get_config` operation** that gathers every module's settings.
- Pros: one request; usable by the console and the CLI.
- Cons: the Ai (or Projects) module would read every other module's state through new Contracts interfaces, a cross module surface that feature 66 should design with the file format.

**Option 3: leave the resource out until feature 66.**
- Pros: no preview shape.
- Cons: misses the feature's done line.

### What `orvano://events` answers

**Option 1: the deliverable event catalog** (chosen): the event types a webhook, a trigger or a realtime subscription can receive, with payload schemas.
- Pros: what an agent needs to write a webhook pattern, a trigger or a subscription; static and safe.
- Cons: not the project's history.

**Option 2: the project's recent events.**
- Pros: shows what happened.
- Cons: reads past every rule (spec 0050 keeps that view to people, with its own audit row); agents already have `get_logs`.

**Option 3: the whole catalog.**
- Pros: no filter.
- Cons: 97 KB, most of it console, member and instance events no app receives.

### How prompts carry the project's state

**Option 1: fixed text that names the tools and resources to read** (chosen), plus a line naming the scopes the steps need that the token lacks.
- Pros: a prompt makes no request, so it cannot widen what an agent sees and needs no size budget; every client shows text; the state is one resource read or tool call away, under the usual checks.
- Cons: the agent makes the reads itself after the prompt.

**Option 2: text messages with live reads embedded as fenced JSON.**
- Pros: the agent starts with the state in hand.
- Cons: a second door for project data beside the resources, with its own redaction, size and refusal rules; a prompt's answer grows with the project; the same reads are already resources.

**Option 3: embedded resource blocks.**
- Pros: structured; a client may show them as attachments.
- Cons: some clients drop them; an explanation of one request has no resource URI.

### How dynamic content is kept free of secrets

**Option 1: a value only scrub of Orvano's secret shapes, plus cutting webhook URLs to their origin** (chosen).
- Pros: catches our own tokens and JWT shaped text wherever a tenant typed them, and the one free text field that may hold a third party's token (a webhook URL); leaves switches such as `"password": true` alone.
- Cons: a third party secret a tenant typed into a description is not caught; no read used here answers one.

**Option 2: `CredentialPatterns.RedactJson`**, the log redaction.
- Pros: one shared rule.
- Cons: blanks whole members by name, so the sign in methods' `password` switch reads `[redacted]`, and its prose rules (`token: …`) blank parts of template subjects; built for logs, not for answers an agent must read correctly.

## Rationale

Embedding the docs follows from *self hosted and offline*: the only docs a server can promise match its own version are the ones it was built with, and C# keeps it to one toolchain. The converter is small because the pages use three components, and the build test that fails on an unknown component keeps it honest. BM25 over sections is the boring choice that answers "returns useful pages": a golden set of fifteen real questions pins it, and nothing has to run beside the server.

The config snapshot follows from *the API is the wall* and *`orvano.json` does not exist yet*: each section is a read the agent may already make through a tool, under the same checks, so the resource is a convenience, never a new door; the shape is named a preview so feature 66 is free to settle the file. The events catalog follows from spec 0050's rule: a feed of the project's events past every rule stays with people.

Putting the catalogs in `Orvano.Wire` follows from *feature 78 comes next*: tool shapes are already there for the same reason, and a CLI serving different prompts than the server would be a drift bug. Fixed text prompts follow from *the API is the wall* and *MCP clients differ*: a prompt that reads nothing cannot become a second door, text is the content every client shows, and listing every prompt for every token costs nothing because each tool it names is checked when called. `get_doc` as a tool follows from the same force: a client that never shows resources to the model still gets the docs.

Scrubbing dynamic content follows from *no secret reaches a model*: none of the reads used answers a secret today, but a schema default or a webhook URL is text a tenant typed. The scrub works on values only, so the answer an agent reads stays true (a sign in switch named `password` is still a boolean), and the cut webhook URL removes the one place a third party token is likely.
