Use the `orvano-quickstart` skill.

This folder holds a bare Next.js app (App Router, TypeScript). Connect it to Orvano.

The project already has a table `notes` with a required text column `title`, and any visitor may read it. Make the home page (`/`) list the title of every note in `<ul aria-label="Notes">`, one `<li>` per note. The page reads the notes each time it is requested, not once at build time.

The app reads the server's address and the project's ID from the environment variables `ORVANO_URL` and `ORVANO_PROJECT` when it runs. It holds no key or token.

Everything is ready for you: `ORVANO_URL` and `ORVANO_PROJECT` are set, `ORVANO_TOKEN` is your agent token for the `orvano` CLI (it is not for app code), the `orvano` CLI is on your PATH and the `orvano` MCP server is connected. `pnpm add orvano` installs the SDK of this server's release. Use pnpm.

No person will answer questions during this run, and an approval request is answered for you. When `pnpm build` passes, stop.
