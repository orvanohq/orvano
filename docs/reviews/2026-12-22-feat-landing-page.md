# Review, feat/landing-page, 2026-12-22

**Reviewed by**: Claude Sonnet 5.6, fresh context (author on Claude Opus 5.6)
**Scope**: 24 files, branch vs main (merge base cd81a4bb)
**Verdict**: Changes requested

## Summary
The change adds a static landing page at `/`, reads its commands from the docs pages at build time and tests it with Playwright and axe. The build side is clean: a missing or moved command fails loudly. The problems are on the front door itself: four sentences claim more than their sources, one of the two drift checks for server needs does not compare the page at all, and the theme select shows the wrong value after the Back button.

## Major
### 🟠 "with your data in PostgreSQL" is false for files, `website/src/pages/index.astro:182`
**Problem**: The sentence is "Eight services in one install, behind one API, with your data in PostgreSQL." File bytes, site files and function sources are not in PostgreSQL. `docs/storage/s3.mdx:6` says "By default Orvano keeps file bytes on your server's disk", and `docs/start/install.mdx` tells the reader to back up the `orvano-storage` and `orvano-sites` volumes apart from the database.
**Why it matters**: A visitor may conclude that a database dump holds everything.
**Suggested fix**: Say what is in PostgreSQL ("your tables and users in PostgreSQL, files on your disk or S3"), or drop the clause.

### 🟠 The SDK sentence promises all eight services from every SDK, `website/src/pages/index.astro:186`
**Problem**: "Call them from TypeScript, ... from Dart and Flutter, from C#, or from the orvano command line." The generated services of the TypeScript, Dart and C# packages hold nothing for Sites or Webhooks (only `@orvano/management`, which is never published, does), and `sdks/csharp/Orvano.Sdk` has no realtime client. `docs/sdks/csharp.mdx` calls it a server SDK with no sign in flow. The command line does cover them.
**Why it matters**: A C# or Dart developer picks Orvano expecting calls that do not exist.
**Suggested fix**: Claim less, for example "SDKs for TypeScript (with Next.js helpers), Dart, Flutter and C#, and the orvano command line", with no "Call them from".

### 🟠 "AI coding agents can use all of it" is stronger than the docs, `website/src/landing/content.ts:12`
**Problem**: The meta and Open Graph description says "built so AI coding agents can use all of it." `docs/start/mcp.mdx` ("What an agent cannot do alone") keeps site settings, environment values, domains, GitHub links and several deletes with people, `docs/start/agent-tokens.mdx` says an agent never changes members or project settings, and the tool tables have no file upload, topic send or custom domain tool.
**Why it matters**: This is the sentence search results and link previews show. AC-5 is about exactly this.
**Suggested fix**: "built for AI coding agents, with limits you set" or similar. Change the Metadata table of spec 0100 with it.

### 🟠 "Every change is in the audit log under the agent's name" is false for approved changes, `website/src/pages/index.astro:273`
**Problem**: `docs/start/approvals.mdx:71`: "It runs as you. The migration's `applied_by` and its audit row name you, not the agent." The bullet right above is about exactly those approved drops and deletes. (`docs/start/mcp.mdx:8` has the same loose sentence.)
**Why it matters**: Someone who filters the audit log by the agent will not find the drop it asked for, only the request.
**Suggested fix**: "The agent's changes are in the audit log under its name. A change you approve is logged under yours." Add the words to the approvals test.

### 🟠 Two of the four server needs can drift without a failure, `website/tests/landing.spec.ts:197`
**Problem**: The test checks four typed literals against the install page, then checks only "Server" and "System" on the landing page. It never reads `needs` (beyond `toBeTruthy` on one entry). Changing `content.ts` to "8080, open to the internet", or a wrong "Address" text, passes.
**Why it matters**: AC-7 says the test fails when the server needs differ from the install page's.
**Suggested fix**: Keep, in one table, each need's name, its page text and the install page words that back it; assert the keys equal `needs` names, each rendered `dd` equals its `needs` text, and each backing phrase is on the install page. Derive the number phrase for "Server" from `needs` itself, so a changed figure on either side fails.

### 🟠 After Back, the theme select shows a stale value, `website/src/pages/index.astro:341`
**Problem**: Reproduced against the built site: open `/`, follow Docs, choose Light, press Back. The page is light and storage says `light`, but the select shows **Auto**. The script sets `select.value`, then the browser's form state restoration (a `back_forward` load) puts the old value back. Choosing Auto then fires no `change`, so it cannot be chosen until another value is picked first. A back/forward cache restore (other browsers) would also keep the old theme.
**Why it matters**: AC-10 (the choice is shared both ways), and the control lies to the reader.
**Suggested fix**: Put `autocomplete="off"` on the select, and on `pageshow` re-read storage and apply both the theme and the value. Add a test that uses `page.goBack()`; the round trip test only uses `goto`.

## Minor
### 🟡 The three "next step" sentences are hand typed and untested, `website/src/landing/snippets.ts:53`
The spec says each setup is "followed by the docs page's own next step". These are copies, one holds a command (`/mcp`), and nothing compares them with `docs/start/mcp-oauth`. Read the paragraph from the page, or assert its words in `landing.spec.ts`.

### 🟡 What an agent cannot do is not asserted on the page, `website/tests/landing.spec.ts:145`
The test reads only the docs pages. The three rules, the links to tokens, `orvano mcp` and `llms.txt`, the block labels and "Claude Code open" could all be removed or reworded with every test green (AC-4). Assert the list's text on `/` next to the docs words.

### 🟡 "Read the install guide" is under 24px and the test leaves it out, `website/src/pages/index.astro:224`
It is a link alone in its paragraph, so not in a sentence, and measures 155x20 at 375px. AC-11 asks for 24x24; the selector at `tests/landing.spec.ts:421` does not include it. It passes WCAG 2.5.8 only through the spacing exception. Make it `inline-block` with a 24px minimum and add it to the selector.

### 🟡 Some service backing words are too weak to fail, `website/tests/landing.spec.ts:123`
"plan", "apply", "link", "templates", "topics", "signed" are substrings found on almost any docs page (a Markdown link contains "link" in prose often enough). Use phrases that carry the claim, such as "magic link", "plan, read and then apply", "Standard Webhooks".

### 🟡 Type sizes are raw where tokens exist, `website/src/landing/landing.css:132`
AC-9: fonts come from the tokens, with the hero title the one exception. `14px` (nine places), `18px` (`.brand`), line heights of `22px`, and `16px`/`24px` on `h3` are literals. Use `--text-body`, `--text-h2`, `--text-small`, `--text-h3` and their line heights. The 16px body is named by the spec.

## Nits
- ⚪ `website/src/pages/index.astro:265`, "for at most 30 days" is true of one token; `orvano mcp` renews its session token (`docs/start/local-mcp.mdx`) and an operator can raise the cap to 90 days.
- ⚪ `website/src/pages/index.astro:259`, "Every Orvano server runs an MCP server": `ORVANO_MCP_ENABLED=false` turns it off.
- ⚪ `website/src/pages/index.astro`, the "Selected" state does not say to press the copy keys.
- ⚪ `website/src/pages/index.astro`, headings inside `summary` are not exposed as headings by some screen readers.
- ⚪ `website/src/landing/landing.css:441`, the services hairlines are a background showing through a gap, so they would disappear in forced colours; the copy button (`border: 0`) would lose its outline too. A `border: 1px solid transparent` covers the button.
- ⚪ `website/src/landing/landing.css`, below 560px `display: grid` on table rows can drop table semantics in Safari.

## Strengths
- `docsFence` is small, pure and strict: a missing, repeated or reordered heading fails the build with the page and heading named, and the unit tests cover fences inside fences and CRLF.
- The theme rule matches Starlight's `ThemeProvider` exactly, survives blocked storage, and the no JavaScript state hides every dead control.
- The status line and the "does not work yet" note are plain and placed where a reader needs them.

## Test coverage
Commands, links, themes by `goto`, axe, phone widths, weight and metadata are covered and the assertions mostly run over lists whose length is checked first. Gaps: two server needs, the agent rules and next step sentences, back navigation. I did not run the suite (another run owns `dist`).

## Outside this diff
`docs/operate/security.mdx` (linked from the page's footer) says an agent "never deletes anything until a person approves it", but agents delete rows, users and files at once. Spec 0100 says so itself. The page that owns it should be corrected.

## Resolution, 2026-12-22

- **Major 1 to 4 (claims)**: all four sentences changed, on the page and in spec 0100. The agent rules and the data sentence are now compared with the docs pages by a test.
- **Major 5 (server needs)**: every row is compared with the page's text and with one bullet of the install page. Changing the ports in the built page fails the test.
- **Major 6 (Back)**: `autocomplete="off"` and a `pageshow` sync, with a `goBack` test and one for a page the browser kept whole. Both fail without the fix.
- **Minors**: all five fixed. Changing a next step sentence in the built page fails its test.
- **Nits fixed**: the token lifetime, "Your Orvano server", the copy keys (said in the status region), the services' lines and the copy button in forced colours.
- **Nits left**: headings inside `summary`, which keep the heading order whole where they are exposed; the phone layout's `display: grid` on table rows, where the text still reads in order.
- **Outside this diff**: the sentence on `docs/operate/security.mdx` is handed to the docs work (feature 90).
