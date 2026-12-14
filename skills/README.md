# Orvano skills

Agent Skills for building apps on [Orvano](https://orvano.dev), the self hosted backend. Each folder holds one `SKILL.md`: when to use it, the exact SDK calls, common mistakes and a checklist to run before you finish. Coding agents that read Agent Skills (Claude Code, Codex, Cursor, Copilot, Gemini CLI, Windsurf and others) pick the right one for the job.

| Skill | Use it when |
|---|---|
| `orvano-quickstart` | You start any app on Orvano, or work in a project for the first time |
| `orvano-auth-nextjs` | You add sign up, sign in and sessions to a Next.js app |
| `orvano-auth-flutter` | You add sign in to a Flutter app |
| `orvano-schema-design` | You create or change tables |
| `orvano-permissions` | You decide who may read or write rows and files |
| `orvano-storage-uploads` | You upload, serve or transform files |
| `orvano-realtime` | You show changes live, or add presence and broadcast |
| `orvano-functions` | You write, deploy or call functions |
| `orvano-deploy-site` | You put a static front end online |
| `orvano-email` | You send email to your users |
| `orvano-debugging` | A call fails or the app misbehaves |

## Install

The Orvano CLI writes the skills where your agent looks, and stamps each copy with its release:

```bash
orvano skills install
```

It finds your agents from the files in your project (`CLAUDE.md`, `.cursor/`, `AGENTS.md` and so on), or you name them with `--agent`. `orvano skills update` refreshes the copies you have not edited and keeps the ones you have. An agent with only the Orvano MCP server reads the same skills with the `get_skill` tool.

You can also copy a folder by hand into your agent's skills folder, such as `.claude/skills/` or `.agents/skills/`. Use the tag that matches your Orvano server, since a skill shows the SDK calls of its release.

## Where these come from

This repository is generated from the `skills/` folder of [orvanohq/orvano](https://github.com/orvanohq/orvano) at each release, and takes no pull requests. To suggest a change, open an issue or a pull request there.

MIT licensed, see [LICENSE](LICENSE).
