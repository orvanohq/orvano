Use the `orvano-permissions` skill.

The Orvano project has a table `notes` (a required text column `title`) with no rules yet, so nobody can use it. Set these rules on the server:

- Table `notes`: a signed in user may create notes; only a note's owner may read, update and delete it; guests may do nothing.
- A new bucket `avatars`: public, so anyone may read its files by a plain link (its `read` rule is `any`); any signed in user may upload; only a file's owner may delete it; nobody may update.

This folder holds a bare Next.js app; it needs no change, but it must still build.

Everything is ready for you: `ORVANO_URL` and `ORVANO_PROJECT` are set, `ORVANO_TOKEN` is your agent token for the `orvano` CLI (it holds the `admin` scope, so it may set rules), the `orvano` CLI is on your PATH and the `orvano` MCP server is connected. Use pnpm.

No person will answer questions during this run, and an approval request is answered for you. When `pnpm build` passes, stop.
