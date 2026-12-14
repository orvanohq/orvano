Use the `orvano-functions` skill.

This folder is empty. Make an Orvano function:

- A `node22` function named `greet`, with its code in `functions/greet/` (start from the runtime's starter). For a request such as `GET /?name=Ada` it answers the JSON `{"hello": "Ada"}`.
- Only signed in users may call it (its `invoke` rule is `users`). Set this through `orvano.json` and `orvano apply`. Leave `source` out of `orvano.json` and do not deploy: this server has no executor to build functions, so a deploy would fail.
- The person tells you the project needs a secret `GREETING_PREFIX` whose value is `hi` (not a real secret). Set it with `orvano secrets set`, giving the value on standard input.

Everything is ready for you: `ORVANO_URL` and `ORVANO_PROJECT` are set, the `orvano` CLI on your PATH is already signed in with the person's own login (a member of the project), and the `orvano` MCP server is connected.

No person will answer questions during this run, and an approval request is answered for you. When `npm install` passes in `functions/greet`, stop.
