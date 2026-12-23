# Verify: console completeness pass · spec 0098

Two runs back these steps.

- **L** (live): `tools/Orvano.SdkTestServer` from this checkout (Postgres 17, the host in Release) with `Console__RootPath` set to the built `console/out`. The project is filled with `orvano apply` (sign in methods, both OAuth providers, platforms, buckets, rooms, topics, templates, webhooks), and an admin, a developer and a viewer each join through their own invitation link in a browser.
- **S** (suite): build the console, then `pnpm --filter @orvano/console test:e2e:all` (Chromium, Firefox and WebKit against `console/out`).

Verified 2026-12-22.

## The export

- [x] As the admin, the developer and the viewer, open Settings, Export and press Export orvano.json → one file `orvano.json`, equal byte for byte to what `orvano pull` writes for the project (`cmp`) → AC-2, AC-3 (L, and Firefox too)
- [x] Search the file for the Google secret and the webhook URL's token given to `orvano apply` → neither is there; the page lists `APPLE_PRIVATE_KEY`, `GOOGLE_CLIENT_SECRET` and `WEBHOOK_URL_1` → AC-4, AC-6 (L)
- [x] Make a read fail, also the second page of a list → nothing downloads, the page says why, and Try again downloads → AC-5 (S, `export.spec.ts`)
- [x] Change the project after an export and during one → the result goes away and nothing downloads → AC-6 (S)
- [x] Run Export orvano.json from the command palette → the page opens and the file downloads → AC-7 (S)
- [x] `dotnet test --project cli/Orvano.Cli.Tests` for `ConfigEscapesTests` and `ConfigExportDiffTests` → the C# builder writes the same fixture, and the escape table equals the encoder → AC-3

## Every page

- [x] Open 42 pages as each of the three roles on the live server → one `h1` each, no alert, no failed or refused request, no page error, nothing left loading → AC-1, AC-8, AC-9 (L)
- [x] As the viewer, read the notes → each page with a change a viewer may not make says who can → AC-8 (L)
- [x] The page walk: every entry of `pages.ts` per role, loading, failed, each read failing alone, not found, axe in both themes → AC-1, AC-8 to AC-10, AC-14, AC-16 (S, `completeness.spec.ts`)
- [x] Load more: the label, the focus, a failed page beside the rows, the end note → AC-11 (S, `focus.spec.ts`)
- [x] Add a platform and a room rule, delete the rule, close a dialog with Escape → each change is announced, and focus is on the button that opened the dialog, or on the section's heading after the delete → AC-12, AC-13 (L in Firefox, S in all three)
- [x] `border-strong` against its four surfaces → 3:1 or more in both themes → AC-14 (S, `tokens.spec.ts`)
- [x] Delete a topic → it asks for its key → AC-15 (S, `email.spec.ts`)
- [x] The flows of functions, secrets, triggers and GitHub links → AC-18 (S)

## CI and docs

- [x] `actionlint .github/workflows/ci.yml` → clean; the gate job runs always and passes only when the build and every browser did → AC-17
- [x] `echo tools/fixtures/config/export/answers.json | .github/scripts/ci-changes.sh` and the same for `contract/openapi.json` → `console_e2e=true` → AC-17
- [x] `/docs/cli/config-as-code/` describes the export and compares it with `orvano pull` → AC-19

## Not checked live

- [ ] Safari on the live server: it drops Secure cookies on plain `http://127.0.0.1`, so nobody can stay signed in there. A server behind HTTPS is not affected. The suite covers WebKit with a mocked API.
