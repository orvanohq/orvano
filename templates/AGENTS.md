# Templates

## Overview

The starter apps `orvano init --template next|flutter|dart` writes (spec 0079), and the `AGENTS.md` block `orvano init --agent` writes (`agent/`). The CLI embeds `next/`, `flutter/`, `dart/` and `agent/` (`cli/Orvano.Cli/Orvano.Cli.csproj`), and each release mirrors this folder, without this file, `CLAUDE.md` and `ci/`, to the public `templates` repository (`.github/scripts/release-templates.sh`).

## Layout

- `<name>/template.json`: `description`, `sdk` and `next_steps`. Read by `init`, never written.
- A file or folder named `dot_<x>` is written as `.<x>` (so `.gitignore` and `.env.local` do not act in this repo).
- A file ending `.tmpl` has its placeholders filled and is written without the ending: `{{orvano_url}}`, `{{project_id}}`, `{{project_name}}`, `{{package_name}}`, `{{dart_package}}`, `{{sdk_version}}`, `{{template}}`. Every other file is written byte for byte.
- `agent/AGENTS.md.tmpl` is the block; `agent/stack-<name>.md` is the stack part added with `--template <name>`.
- `ci/render.sh` renders a template with fixed values and the local SDK, for CI only.

## Rules

- A template never holds `orvano.json`, `.orvano/`, `orvano/`, `AGENTS.md`, `CLAUDE.md`, editor settings (`.mcp.json`, `.cursor/`, `.vscode/`, `.codex/`, `.gemini/`), a lockfile, a key or a token. At most 64 files and 512 KiB each. `ProjectTemplatesTests` checks all of it and that the embedded files equal this folder.
- Every SDK dependency is exactly `{{sdk_version}}`, the CLI's version and so the server's (spec 0102: a caret would move to the next beta on its own). The CLI integration test and `ci/render.sh` swap it for the local SDK.
- Keep each template minimal: password sign up and sign in against a new project with no other setup. A change here needs its build to pass: `InitIntegrationTests` builds `next` and runs `dart`; the `flutter` CI job analyzes and tests `flutter`.
