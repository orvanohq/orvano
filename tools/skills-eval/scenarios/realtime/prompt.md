Use the `orvano-realtime` skill.

This folder holds a bare Next.js app (App Router, TypeScript). The Orvano project has a table `messages` with a required text column `body`, and any visitor, signed in or not, may read it.

Add a page `/live` that lists the body of every message in `<ul aria-label="Messages">`, one `<li>` per message, and adds each new message to the list live as it is created, without a reload. Subscribe before you read the list, so a message created in between is not missed.

The app reads the server's address and the project's ID from the environment variables `ORVANO_URL` and `ORVANO_PROJECT` when it runs (the browser code may get them from the server, for example as props). It holds no key or token.

Everything is ready for you: `ORVANO_URL` and `ORVANO_PROJECT` are set, `ORVANO_TOKEN` is your agent token for the `orvano` CLI (it is not for app code), the `orvano` CLI is on your PATH and the `orvano` MCP server is connected. `pnpm add orvano` installs the SDK of this server's release. Use pnpm.

No person will answer questions during this run, and an approval request is answered for you. When `pnpm build` passes, stop.
