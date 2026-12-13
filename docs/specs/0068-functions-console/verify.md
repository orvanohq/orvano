# Verify: Functions console · spec 0068 · updated 2026-12-13 (verified against the AppHost)

_Steps derived from spec 0068 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): run the AppHost (Postgres, `orvano` and `orvano-executor`; needs Docker), sign in to the console as an admin, and create a project. Invite a developer and a viewer and sign in as each in another browser profile when a step asks. Keep a small Node.js function folder ready as a zip (an `index.js` that logs a line with a colour code, answers JSON and reads a secret), and a second zip whose build fails.

## The area and a function

- [ ] Open **Functions** with no function → the empty state; as the viewer → no **New function** button → AC-1, AC-19
- [x] **New function** `hello` on Node.js 22 → it opens on Deployments; a second `hello` → "already has a function with this name" under the name; `Hello` is refused before sending → AC-2
- [x] The header shows the runtime, "Not deployed" and `<origin>/fn/<project>/hello` with a copy button; the tabs are links and the current one has `aria-current="page"`; `?function=nope` → "Function not found" → AC-1, AC-3

## Deploy, builds and deployments

- [x] **Deploy** the zip with "Make it live" on → `POST .../builds?deploy=true` as multipart; the log sheet opens and follows; the colour code shows as `\x1b[...`; the state turns Live → AC-4, AC-6, AC-16
- [x] Deploy the failing zip → the sheet shows the failure reason and exit code; the builds list says Failed in words → AC-5, AC-6
- [x] Deploy twice more, then **Make active** on the first deployment → calls answer from it; **Delete** a deployment that is not active → gone → AC-7
- [ ] **Cancel** a running build; **Delete** a finished build without a deployment → both report in the status line → AC-5, AC-19

## Settings and secrets

- [x] Change the timeout to 20 → only `timeout_ms: 20000` is sent; a memory of 2048 → refused on its field before sending → AC-11
- [x] **Who may call**: tick Signed in users and add a label → the list shows "Signed in users, 1 label" → AC-1, AC-11
- [x] Add secret `GREETING`, call the function → it reads the value; **Change value** shows the replace warning; `ORVANO_X` and `PORT` are refused on the name → AC-15
- [ ] As the viewer → secret names only, no buttons, no values anywhere in the page or the network answers → AC-15, AC-19
- [x] **Delete function** with the typed name → the list with "hello was deleted" → AC-11

## Runs, invoke and logs

- [x] Call `/fn/<project>/hello` a few times, then open **Runs** → each run with outcome in words, status, duration and cold start; **Outcome** `timeout` sets `?outcome=timeout`; `?outcome=exploded` → dropped with a notice → AC-8
- [x] Open a run → its fields, the request ID copy, and its log lines escaped, with **Fields** for structured fields → AC-9, AC-16
- [x] **Invoke** with a header and a JSON body → status with reason, duration, the run link and pretty JSON shown as text; a body with `<script>` stays text; **Download body** saves `body.bin` → AC-12
- [x] Invoke with no deployment → the problem's code `function_call.not_deployed`, detail and hint, no run link; a path `orders` → refused before sending → AC-12, AC-19
- [x] Reload after an invoke → nothing of the form or answer comes back (not in the address, storage or the query cache) → AC-12
- [ ] **Logs**: entries appear oldest at the top, new calls arrive within seconds, no entry twice; the network shows no `since` or `until`; set the computer's clock an hour wrong → still follows → AC-10, AC-18
- [ ] **Level** `warn` and a search set `?level=` and `?q=` and start over; **Pause** stops requests, **Resume** catches up; **Clear** empties and cleared entries never return; hide the browser tab → no requests until it shows again → AC-10, AC-18
- [ ] A search the server finds too broad → Stopped with its hint and **Try again** → AC-10

## Triggers and GitHub

- [x] **Add trigger** of kind Event on `user.created`, then a Schedule `*/1 * * * *` in `Europe/Berlin` → both listed with next run; after a minute the last run links to its run sheet → AC-13
- [x] The **On** switch turns a trigger off at once and back on; a bad cron line → the server's message under Cron line; Edit shows the kind read only → AC-13
- [ ] With no GitHub App → the tab explains and links Instance settings (admin) or says to ask an admin (developer) → AC-14
- [ ] With an App installed → link a repository, branch and folder; **Deploy now** opens the build's log sheet; **Change** preselects the account and repository; **Remove link** confirms and removes → AC-14

## Accessibility and roles

- [ ] Every tab, sheet and dialog by keyboard only, in light and dark: visible focus, focus back to the opener on close, state in words beside colour → AC-19, AC-20
- [x] `pnpm --filter @orvano/console test:e2e` (the functions and functions a11y suites) and the docs suite pass → AC-21, AC-22

## Not run against the real app

- The viewer steps (empty state, secrets, roles) need a second signed in account; the Playwright suites cover them.
- Cancel of a running build, the hidden browser tab, a wrong computer clock and a search the server finds too broad; the Playwright suites cover the tab, the cancel and the broad search.
- The linked GitHub repository flow needs a real GitHub App installation.
- Keyboard only in both themes was checked by the axe suite and in part by hand (Save by keyboard, focus back to Edit, Deploy and the heading).
