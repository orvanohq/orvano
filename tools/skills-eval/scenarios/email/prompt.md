Use the `orvano-email` skill.

This folder holds a bare Dart console app, the backend of a product. SMTP is already set up for the server. Do this:

- Make an email topic with the key `news` (name `News`).
- Make an email template with the key `welcome`, the subject `Welcome, {{name}}` and a short text body, where `name` is a variable of your own.
- Add a command `dart run bin/send_welcome.dart <user_id> <name>` that sends the `welcome` template to that one user with that name, and exits 0 once the send is accepted.

The backend reads the server key from the environment variable `ORVANO_SERVER_KEY` (it is also in `.env.local`, which is not committed), and the server's address and project's ID from `ORVANO_URL` and `ORVANO_PROJECT`. Never write the key into a file.

Everything is ready for you: `ORVANO_TOKEN` is your agent token for the `orvano` CLI, the `orvano` CLI is on your PATH and the `orvano` MCP server is connected. `dart pub add "orvano:any"` adds the Dart SDK of this server's release.

No person will answer questions during this run, and an approval request is answered for you. When `dart pub get` and `dart analyze --fatal-infos` pass, stop.
