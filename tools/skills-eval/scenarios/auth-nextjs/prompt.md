Use the `orvano-auth-nextjs` skill.

This folder holds a bare Next.js app (App Router, TypeScript). Add email and password sign in with Orvano:

- `/sign-up`: a form with fields labelled `Email` and `Password` and a button `Sign up`. A new account lands on `/account`.
- `/sign-in`: the same fields and a button `Sign in`. A signed in user lands on `/account`.
- `/account`: shows the signed in user's email and a button `Sign out`, which signs out and leaves the page. A visitor who is not signed in is sent to `/sign-in`.

Password sign up is already on for the project, and the app's origin `http://localhost:3000` is already a web platform of the project. The app runs on port 3000 with `pnpm start`.

The environment variables `ORVANO_URL` and `ORVANO_PROJECT` hold the server's address and the project's ID; put them where the skill says the app reads them. The app holds no key or token.

Everything is ready for you: `ORVANO_TOKEN` is your agent token for the `orvano` CLI (it is not for app code), the `orvano` CLI is on your PATH and the `orvano` MCP server is connected. `pnpm add orvano` installs the SDK of this server's release. Use pnpm.

No person will answer questions during this run, and an approval request is answered for you. When `pnpm build` passes, stop.
