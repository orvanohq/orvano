# Orvano.SdkTestServer

Starts a real, provisioned Orvano for the SDK integration tests ([spec 0020](../../docs/specs/0020-dart-sdk-core/index.md), AC-21). You need .NET and Docker, nothing else.

```bash
dotnet run --project tools/Orvano.SdkTestServer                      # from the repo root
dotnet run --project tools/Orvano.SdkTestServer -- --no-build        # when the host is already built in Release
```

It starts Postgres 17 and Mailpit with Testcontainers, starts the OIDC stub provider (`tools/Orvano.OidcStub`, spec 0022) on a free loopback port, builds and runs `server/src/Orvano.Host` on a free `127.0.0.1` port, then provisions it through the public API: it claims the instance, waits for the admin member, creates the project `sdk-tests`, registers the web platform `http://app.localhost` and an `ios` and an `android` platform `com.orvano.example` (spec 0025, the Flutter sample's app scheme), points SMTP at Mailpit, saves the stub's Google and Apple clients with their native client IDs (`stub-ios-client.apps.example.com` for Google, `com.orvano.example` for Apple; the host's discovery settings point at the stub) creates the bucket `sdk-files` (spec 0041; file bytes go to a fresh temporary folder, `Storage__RootPath`, and function build sources beside them, `Functions__SourcePath`, spec 0055, and site files, `Sites__RootPath`, spec 0076, all removed on stop) and creates a server key holding every scope (so `storage.read` and `storage.write`). When it prints `Ready: <file>`, the file holds:

```json
{"url":"http://127.0.0.1:<port>","project":"prj_…","server_key":"ork_…","mailpit_url":"http://127.0.0.1:<port>","redirect_url":"http://app.localhost/auth","oauth_providers":"google apple","oidc_url":"http://127.0.0.1:<port>","app_scheme":"com.orvano.example"}
```

The file also holds `forwarding_key`, `cli_token`, `cli_token_mcp` (a second CLI login for the `orvano mcp` suite, spec 0072, since the CLI suite's logout revokes `cli_token`), `cli_token_config` (a third, for the config as code suite, spec 0075), `cli_token_init` (a fourth, for the `orvano init` suite, spec 0079), `cli_token_eval` (a fifth, for the skills eval, spec 0081, which makes a project per attempt as the admin), `cli_token_site` (a sixth, which the eval signs in to the CLI of its `agent_login` scenarios, deploy-site and functions, since sites and invoke rules take a member's login), and three agent tokens: `agent_token` (`database.read`), `agent_token_cli` (`database.read`, `database.write`) and `agent_token_mcp` (`database.read`, `database.write`, `admin`, for the live MCP check of spec 0035), and `bucket` (`sdk-files`). The suites share the bucket: each uploads under a unique name and never asserts on the whole list.

| Option | What it does |
|---|---|
| `--out <file>` | Where to write the file (default `.sdk-test-server.json` at the root, git ignored) |
| `--root <dir>` | The repo root (default the current folder; it must hold `Orvano.slnx`) |
| `--no-build` | Skips `dotnet build server/src/Orvano.Host -c Release` |
| `--exit-on-stdin-close` | Also stops when standard input closes (off by default, because a background job in CI has no standard input) |

It runs until Ctrl+C or `SIGTERM`, then stops the host, removes the containers and deletes the file. The host's output goes to `<file>.log`, which stays for you to read. A failing step prints its name and exits `1` after cleaning up.

The host runs with rate limits off, the breached password check off and a refresh reuse grace of zero, so tests are fast and never reach the internet. Those paths are proven by unit tests instead.

The stub approves every sign in at once as one fixed account, so a test plays the browser: it opens the `authorization_url` without following redirects, follows the stub's `303` to Orvano's callback and that one's `303` to the app page, and hands that address to the SDK. For a native sign in (spec 0025) a test asks the stub for an ID token instead: `POST {oidc_url}/{google|apple}/native_token` with the form fields `aud`, `nonce` (the lowercase hex SHA-256 of the raw nonce) and optionally `sub`, `email`, `email_verified` and `name` answers `{"id_token": "…"}`.

The tool references only `Orvano.OidcStub`, and none references it (`ReferenceRules.cs`).

The host also serves static sites at `http://sites.localhost:<port>` (`Sites__BaseUrl`, spec 0081), on its own port: request `<site>.sites.localhost` at `127.0.0.1:<port>` with that `Host` header.
