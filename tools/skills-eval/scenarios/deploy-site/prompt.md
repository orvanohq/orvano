Use the `orvano-deploy-site` skill.

This folder holds a small Vite site; `pnpm build` writes `dist/`. Put it online on the Orvano server:

- Create a site named `hello-` followed by the value of the environment variable `ORVANO_EVAL_ID` (site names are unique across the server), with the public production variable `GREETING` set to `hello-eval`.
- Make the page read its public variables the way the skill describes, and show the value of `GREETING` in the element `#greeting`.
- The site will get a client side router later, so a path with no file must serve the app's page.
- Build it, and deploy `dist/` straight to production.

Everything is ready for you: `ORVANO_URL` and `ORVANO_PROJECT` are set, the `orvano` CLI on your PATH is already signed in with the person's own login (a member of the project, which sites need), and the `orvano` MCP server is connected. Use pnpm.

No person will answer questions during this run, and an approval request is answered for you. When the deploy is done and `pnpm build` passes, stop.
