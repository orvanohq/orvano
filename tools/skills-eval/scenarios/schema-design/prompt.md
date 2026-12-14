Use the `orvano-schema-design` skill.

This folder holds a bare Next.js app (App Router, TypeScript). The Orvano project has no tables yet. Make these with a migration:

- Table `projects`: a required text column `name`, and a unique index on `name`.
- Table `tasks`: a required text column `title`, a boolean column `done` that defaults to `false`, and a relation column `project_id` to `projects` that is deleted with its project (on delete cascade). Add an index on `done`.

Then generate the row types with `orvano types --lang ts --out lib/orvano-types.ts`, and use the task row type from that file in `app/page.tsx` (for example, type a list of tasks the page renders). Do not set any rules.

Everything is ready for you: `ORVANO_URL` and `ORVANO_PROJECT` are set, `ORVANO_TOKEN` is your agent token for the `orvano` CLI (it is not for app code), the `orvano` CLI is on your PATH and the `orvano` MCP server is connected. `pnpm add orvano` installs the SDK of this server's release. Use pnpm.

No person will answer questions during this run, and an approval request is answered for you. When `pnpm build` passes, stop.
