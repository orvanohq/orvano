# Orvano

**The AI native backend you host yourself.** Auth, database, storage, realtime, functions, webhooks, sites and email on .NET 10 and PostgreSQL, built for app developers and for the coding agents that build with them.

> [!WARNING]
> **Orvano is in public beta.** You can [install it](website/src/content/docs/docs/start/install.mdx) and try it. Any beta may change the API and the settings, and [Known gaps](website/src/content/docs/docs/start/known-gaps.mdx) lists what is missing. Your data moves along with every [upgrade](website/src/content/docs/docs/operate/upgrades.mdx) from one beta to the next. The project reviewed itself against a written [threat model](docs/security/threat-model.md); nobody outside it has tested Orvano yet, so keep a backup and don't run anything you can't afford to lose.

## Where things are

| Folder | What it holds | Licence |
|---|---|---|
| `server/` | The `orvano` host, the `orvano-executor`, shared libraries, the contributor AppHost and tests | Apache-2.0 |
| `server/src/Orvano.Wire/` | Wire types shared with the CLI | MIT |
| `cli/` | The `orvano` command line tool (one native binary) | MIT |
| `console/` | The dashboard, served by `orvano` at `/console` | Apache-2.0 |
| `website/` | The docs site and the landing page | Apache-2.0 |
| `contract/` | The generated API contract (OpenAPI, events, errors) | Apache-2.0 |
| `deploy/` | Docker Compose, Caddy and Dockerfiles for self hosting | Apache-2.0 |
| `docs/` | Design, scope and specs for building Orvano | Apache-2.0 |

The TypeScript, Dart, Flutter and C# SDKs are in `sdks/`, each MIT licensed with its own `LICENSE` file. [Versions and compatibility](website/src/content/docs/docs/operate/compatibility.mdx) says which version goes with which server.

## Try it from source

You need the .NET 10 SDK, Node.js 26 with pnpm, and Docker (only to run the stack).

```bash
dotnet build Orvano.slnx
dotnet test --solution Orvano.slnx
dotnet run --project server/src/Orvano.AppHost
pnpm install && pnpm -r build
```

[CONTRIBUTING.md](CONTRIBUTING.md) has the full setup and how to send a change.

## Something broke, or something is missing?

[Tell us on GitHub](https://github.com/orvanohq/orvano/issues/new/choose). One place for problems, ideas and questions; the forms ask for what we need to help.

## Security

Please don't report security problems in public issues. [SECURITY.md](SECURITY.md) explains how to report one privately.

## Licence

The Orvano server is licensed under the [Apache License 2.0](LICENSE). The CLI, `Orvano.Wire` and the SDKs are licensed under the MIT License; each of those folders carries its own `LICENSE` file. See [NOTICE](NOTICE).

Contributions are accepted under the licence of the folder they change, with a [Developer Certificate of Origin](https://developercertificate.org/) sign off on every commit.
