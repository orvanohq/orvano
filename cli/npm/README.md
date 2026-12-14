# @orvano/cli

The `orvano` command line tool for [Orvano](https://orvano.dev), the self hosted, AI native backend. It signs in to your Orvano instance, links a folder to a project, applies migrations, deploys functions, runs a local stack and more.

```bash
npx @orvano/cli --version
```

Or install it in a project or globally:

```bash
npm install --save-dev @orvano/cli
npm install --global @orvano/cli
```

Then run `orvano`. Start with the [CLI quickstart](https://orvano.dev/docs/cli/quickstart/).

## How it installs

`orvano` is one native binary with no runtime. This package holds a small Node launcher, and npm installs the binary for your machine from one of its optional dependencies:

| Package | Platform |
|---|---|
| `@orvano/cli-linux-x64` | Linux x64 (glibc) |
| `@orvano/cli-linux-arm64` | Linux arm64 (glibc) |
| `@orvano/cli-darwin-arm64` | macOS on Apple silicon |
| `@orvano/cli-darwin-x64` | macOS on Intel |
| `@orvano/cli-win32-x64` | Windows x64 |
| `@orvano/cli-win32-arm64` | Windows arm64 |

There is no install script and nothing is downloaded at install time. If you install with `--omit=optional` (or `--no-optional`), the binary is left out and `orvano` tells you so. Alpine and other musl based systems are not supported yet: use another channel from the quickstart or a glibc image.

Homebrew, Scoop and winget install the same binary; see the [quickstart](https://orvano.dev/docs/cli/quickstart/#install-it).

## License

MIT
