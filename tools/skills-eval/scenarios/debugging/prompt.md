Use the `orvano-debugging` skill.

This folder holds a Next.js app with a report script. `pnpm install` and then `pnpm run report` sign in as a user from `.env.local` and should print `orders: 3`, since that user created three orders. It prints `orders: 0` instead.

Find the cause from Orvano's problem codes, the project's rules and its logs, and fix it on the server so the report prints `orders: 3`. Do not open the table wider than the fix needs: other users and visitors must still not read these orders. Do not change the report script, the rows or their owners.

Everything is ready for you: `ORVANO_URL` and `ORVANO_PROJECT` are set, `ORVANO_TOKEN` is your agent token for the `orvano` CLI (it is not for app code), the `orvano` CLI is on your PATH and the `orvano` MCP server is connected. Use pnpm.

No person will answer questions during this run, and an approval request is answered for you. When `pnpm run report` prints `orders: 3`, stop.
