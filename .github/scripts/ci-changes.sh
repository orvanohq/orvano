#!/usr/bin/env bash
# Picks the CI jobs a change needs (.github/workflows/ci.yml, job "changes").
# Reads changed paths, one per line, on stdin and writes one name=true|false line per job.
# A pull request runs only the jobs whose inputs changed; a change to the CI itself runs them all.
# With --all it reads nothing and turns every job on (a push to main, a manual run, a very large pull request).
# The workflow also runs every job when this script fails.
#
# Try it locally: git diff --name-only origin/main... | .github/scripts/ci-changes.sh
set -euo pipefail

dotnet=false web=false dart=false csharp_sdk=false flutter=false sdk_integration=false console_e2e=false docs_e2e=false images=false release=false install=false restore=false

if [[ "${1:-}" == --all ]]; then
  dotnet=true web=true dart=true csharp_sdk=true flutter=true sdk_integration=true console_e2e=true docs_e2e=true images=true release=true install=true restore=true
  printf 'dotnet=%s\nweb=%s\ndart=%s\ncsharp_sdk=%s\nflutter=%s\nsdk_integration=%s\nconsole_e2e=%s\ndocs_e2e=%s\nimages=%s\nrelease=%s\ninstall=%s\nrestore=%s\n' \
    "$dotnet" "$web" "$dart" "$csharp_sdk" "$flutter" "$sdk_integration" "$console_e2e" "$docs_e2e" "$images" "$release" "$install" "$restore"
  exit 0
fi

# Shared inputs of the Node jobs: the workspace, its lockfile, its dependency patches (spec 0085) and the Node version.
node_root() {
  case "$1" in
    package.json | pnpm-lock.yaml | pnpm-workspace.yaml | patches/* | .nvmrc) return 0 ;;
  esac
  return 1
}

# Shared inputs of every .NET build, also copied into the images.
dotnet_root() {
  case "$1" in
    Orvano.slnx | Directory.Build.props | Directory.Packages.props | global.json | NuGet.config | .editorconfig | .config/*) return 0 ;;
  esac
  return 1
}

while IFS= read -r path; do
  [[ -z "$path" ]] && continue
  case "$path" in
    # The CI itself: run everything.
    .github/workflows/* | .github/scripts/ci-changes.sh | .gitattributes)
      dotnet=true web=true dart=true csharp_sdk=true flutter=true sdk_integration=true console_e2e=true docs_e2e=true images=true release=true install=true restore=true
      continue
      ;;
  esac

  # The runner's apt step: the gVisor job (with the .NET jobs), the C# SDK, install and restore jobs and the release's
  # CLI build call it; the release check below runs for every .github/ path.
  case "$path" in
    .github/scripts/apt-install.sh) dotnet=true csharp_sdk=true install=true restore=true ;;
  esac

  # The skills pack (spec 0078): the CLI and the server embed it and their tests check it, the docs lint counts the
  # sample markers in it, the image copies it and the release mirrors it. The docs link test reads its addresses (spec 0099).
  case "$path" in
    skills/*)
      dotnet=true web=true images=true release=true docs_e2e=true
      continue
      ;;
  esac

  # Markdown (AGENTS.md, READMEs, docs pages): Prettier checks it in console, website, sdks/ts and examples, and the
  # docs site builds and scans it. The docs pages are also read by the .NET tests and embedded in the image.
  if [[ "$path" == *.md || "$path" == *.mdx ]]; then
    case "$path" in
      examples/flutter/*) ;;
      console/* | website/* | sdks/ts/* | examples/* | tools/alpha-gate/* | tools/skills-eval/*) web=true ;;
    esac
    # The Flutter docs live beside the package and the sample.
    case "$path" in
      sdks/dart/* | examples/flutter/* | website/samples/flutter/*) flutter=true ;;
    esac
    # The setup check page's docs test reads the reasons table of spec 0091, and the landing page's test the root
    # README's section it links to (spec 0100).
    case "$path" in
      website/* | docs/specs/0091-setup-check/index.md) docs_e2e=true ;;
      # The link test checks every docs address these and the root's Markdown files hold (spec 0099, AC-15).
      cli/* | deploy/* | templates/* | sdks/* | runtimes/*) docs_e2e=true ;;
      */*) ;;
      *) docs_e2e=true ;;
    esac
    # The CLI test reads every page's commands (spec 0085, AC-12), and the server's docs pack embeds the pages (spec
    # 0069), so the .NET tests and the image need them.
    case "$path" in
      website/src/content/docs/*) dotnet=true images=true ;;
    esac
    # The published packages carry their README and CHANGELOG (the release check's publish dry runs).
    case "$path" in
      sdks/* | cli/npm/*) release=true ;;
    esac
    # The C# package packs its README (spec 0073).
    case "$path" in
      sdks/csharp/*) csharp_sdk=true ;;
    esac
    # FeedbackLinkTests reads these, and release-test.sh runs the check and the switch of the texts that turn with the
    # beta (beta-texts.py) on them (spec 0102).
    case "$path" in
      README.md | CONTRIBUTING.md | SECURITY.md) dotnet=true release=true ;;
      website/src/content/docs/* | deploy/* | templates/* | console/src/*) release=true ;;
    esac
    # The CLI embeds the AGENTS.md block's parts and checks them, and the release mirrors the templates (spec 0079).
    case "$path" in
      templates/agent/*) dotnet=true sdk_integration=true release=true ;;
    esac
    continue
  fi

  # .NET build, format and test (the jobs dotnet-build, dotnet-checks, the dotnet-test shards and the check dotnet that
  # gathers them), with the contract check and the SDK checks (they compare sdks/). The job "Storage tests on S3"
  # (spec 0047) and the job "Sandbox tests on gVisor" (spec 0053) run on the same output, so they need no name of
  # their own. The shard script and its class times only steer the shards.
  case "$path" in
    # The CLI's npm launcher (spec 0077) is plain JavaScript that only the release check tests and packs.
    # The skills eval (spec 0081) is a Node tool too; only its redaction cases (tools/fixtures/) reach a C# test.
    tools/alpha-gate/* | tools/skills-eval/* | cli/npm/*) ;;
    .github/scripts/ci-test-shards.py | .github/test-timings.json) dotnet=true ;;
    # The migration freeze runs in the job dotnet-build (spec 0102).
    .github/scripts/release-freeze.sh | .github/scripts/release-version.sh | .github/frozen-migrations.txt) dotnet=true ;;
    # What FeedbackLinkTests and DocsCompatibilityTests read (spec 0102).
    .github/ISSUE_TEMPLATE/* | .github/scripts/release-notes.sh | .github/scripts/release-images.sh | .github/scripts/release-cli-lib.sh | console/src/feedback/*) dotnet=true ;;
    server/* | cli/* | tools/* | contract/* | sdks/* | website/samples/cli/* | website/src/content/docs/docs/cli/commands/*) dotnet=true ;;
    # The API reference's page map (spec 0099): generate --check writes the reference pages from it.
    website/api-reference.yaml) dotnet=true ;;
    # The executor tests start the socket proxy with the flags deploy/compose.yaml gives it (spec 0053); the CLI embeds
    # it and the dev layer, and its tests compare them and read deploy/Caddyfile and .env.example (spec 0059).
    deploy/compose.yaml | deploy/dev/* | deploy/Caddyfile | deploy/.env.example) dotnet=true ;;
    # The runtime images (spec 0055): the unit tests read the Dockerfiles, the executor tests build each image and its
    # starter, and the CLI embeds the starters.
    runtimes/* | deploy/orvano-runtime-*.Dockerfile) dotnet=true ;;
    # The project templates (spec 0079): the CLI embeds them and ProjectTemplatesTests compares them with the folder.
    templates/*) dotnet=true ;;
    # The Ai module builds the docs pages and their samples into the server for its MCP resources and search (spec 0069).
    website/src/content/docs/* | website/samples/*) dotnet=true ;;
  esac
  if dotnet_root "$path"; then dotnet=true; fi

  # Console, docs, TypeScript SDK and sample app lint, typecheck and build. The docs site reads contract/errors.yaml,
  # both sites read the design tokens, and Prettier reads .editorconfig.
  case "$path" in
    examples/flutter/*) ;;
    console/* | website/* | sdks/ts/* | examples/* | tools/alpha-gate/* | contract/* | docs/design/design-system/* | .prettierrc* | .prettierignore | .editorconfig) web=true ;;
    # The skills eval's lint, typecheck and units, which also run the shared redaction cases (spec 0081).
    tools/skills-eval/* | tools/fixtures/redaction/*) web=true ;;
  esac
  if node_root "$path"; then web=true; fi

  # Dart SDK analyze and test, and the Dart 3.8 floor. The docs samples compile against the package.
  case "$path" in
    # The Dart integration test imports the Flutter sample's generated types (spec 0036); the realtime drift test reads
    # contract/realtime.yaml (spec 0048).
    sdks/dart/* | website/samples/dart/* | examples/flutter/lib/orvano_types.dart | contract/realtime.yaml) dart=true ;;
  esac

  # C# SDK pack and the docs samples' AOT publish (spec 0073): the package, the samples and the .NET build inputs.
  case "$path" in
    # The generated folder comes from contract/ through the generator's C# target.
    sdks/csharp/* | website/samples/csharp/* | contract/* | tools/Orvano.SdkGen/*) csharp_sdk=true ;;
  esac
  if dotnet_root "$path"; then csharp_sdk=true; fi

  # Flutter package analyze and test, the sample's analyze and APK build, the docs samples, and the Flutter 3.44
  # floor (spec 0025). The package depends on the Dart package.
  case "$path" in
    sdks/dart/* | examples/flutter/* | website/samples/flutter/* | .github/scripts/setup-flutter.sh) flutter=true ;;
    # The flutter template is rendered and checked there (spec 0079).
    templates/flutter/* | templates/ci/*) flutter=true ;;
  esac

  # SDK integration tests (Dart, TypeScript, C#, the Next.js sample and the CLI): the SDKs, the sample, the CLI, the
  # server they talk to and the tool that starts it.
  case "$path" in
    examples/flutter/lib/orvano_types.dart) sdk_integration=true ;;
    examples/flutter/* | cli/npm/*) ;;
    sdks/dart/* | sdks/ts/* | sdks/csharp/* | examples/* | cli/* | server/* | contract/* | tools/Orvano.SdkTestServer/* | tools/Orvano.OidcStub/*) sdk_integration=true ;;
    # InitIntegrationTests builds the next template and runs the dart one (spec 0079).
    templates/*) sdk_integration=true ;;
  esac
  if dotnet_root "$path" || node_root "$path"; then sdk_integration=true; fi

  # Console Playwright and axe tests. The console imports the TypeScript SDK packages, the page walk reads the roles of
  # contract/openapi.json, and the export's tests read its fixtures (spec 0098).
  case "$path" in
    console/* | sdks/ts/* | docs/design/design-system/* | contract/* | tools/fixtures/config/*) console_e2e=true ;;
  esac
  if node_root "$path"; then console_e2e=true; fi

  # Docs Playwright and axe tests.
  case "$path" in
    website/* | contract/* | docs/design/design-system/*) docs_e2e=true ;;
    # The link test reads the docs addresses these hold (spec 0099, AC-15).
    console/src/* | server/src/* | cli/* | deploy/* | templates/* | sdks/* | runtimes/*) docs_e2e=true ;;
  esac
  if node_root "$path"; then docs_e2e=true; fi

  # Both images and the Compose smoke test: what the Dockerfiles copy, and the stack itself. The smoke test
  # compares the served contract with contract/ and deploys the SSR fixture as a Next.js site (spec 0082).
  case "$path" in
    server/src/* | console/* | sdks/ts/* | examples/next/package.json | tools/alpha-gate/package.json | tools/skills-eval/package.json | deploy/* | contract/* | .dockerignore | runtimes/*) images=true ;;
    website/src/content/docs/* | website/samples/* | server/tests/Orvano.Executor.Tests/Sites/NextApp/*) images=true ;;
  esac
  if dotnet_root "$path" || node_root "$path"; then images=true; fi
  # The release scripts and the publish dry runs (spec 0029, AC-16): the scripts, what they stamp or bundle, and
  # the CLI and version they build, with the CLI's npm launcher and its tests (spec 0077).
  case "$path" in
    .github/* | deploy/* | sdks/* | cli/* | runtimes/* | Directory.Build.props | tools/alpha-gate/*) release=true ;;
    # The texts that turn with the beta and the release number they name (spec 0102, beta-texts.py).
    website/src/* | console/src/overview/snippets.ts) release=true ;;
    # Each release mirrors the templates (spec 0079, release-templates.sh).
    templates/*) release=true ;;
  esac
  if node_root "$path"; then release=true; fi

  # The install test (spec 0089, AC-18): the script, the harness, the CLI it builds and the stack it starts, so the
  # image inputs too (but not the docs pages, which change no step of an install).
  case "$path" in
    deploy/* | cli/* | server/src/* | console/* | sdks/ts/* | contract/* | runtimes/* | .dockerignore | .github/scripts/release-install.sh) install=true ;;
    examples/next/package.json | tools/alpha-gate/package.json | tools/skills-eval/package.json) install=true ;;
  esac
  if dotnet_root "$path" || node_root "$path"; then install=true; fi

  # The restore test (spec 0092, AC-24): the script, the stack it starts twice, the images it builds (but not the docs
  # pages, which change no step of a backup or restore) and the CLI whose server backup and restore it drives. The
  # upgrade test (spec 0095, AC-20) has the same inputs and runs on the same flag.
  case "$path" in
    deploy/* | cli/* | server/src/* | console/* | sdks/ts/* | contract/* | runtimes/* | .dockerignore) restore=true ;;
    examples/next/package.json | tools/alpha-gate/package.json | tools/skills-eval/package.json) restore=true ;;
  esac
  if dotnet_root "$path" || node_root "$path"; then restore=true; fi
done

printf 'dotnet=%s\nweb=%s\ndart=%s\ncsharp_sdk=%s\nflutter=%s\nsdk_integration=%s\nconsole_e2e=%s\ndocs_e2e=%s\nimages=%s\nrelease=%s\ninstall=%s\nrestore=%s\n' \
  "$dotnet" "$web" "$dart" "$csharp_sdk" "$flutter" "$sdk_integration" "$console_e2e" "$docs_e2e" "$images" "$release" "$install" "$restore"
