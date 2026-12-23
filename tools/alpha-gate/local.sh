#!/usr/bin/env bash
# The gate's local mode (spec 0040, AC-12): everything a release would ship, built from this checkout, then started
# the way a fresh server starts it, on http://localhost.
#
#   tools/alpha-gate/local.sh up     # build the images, bundle, npm package and CLI; start the stack; print the run line
#   tools/alpha-gate/local.sh down   # remove the stack, its volumes, the three local image tags and the scratch folder
#
# Needs Docker, .NET 10, Node 26 with pnpm, git and openssl. The scratch folder is $ALPHA_GATE_SCRATCH, by default
# orvano-alpha-gate under $TMPDIR, and must be outside the checkout. Ports 80 and 3100 must be free.
set -euo pipefail

fail() { printf 'local.sh: %s\n' "$*" >&2; exit 1; }
step() { printf 'local.sh: %s\n' "$*" >&2; }

readonly version=0.3.0-gate.local project=orvano-gate
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
root="$(git -C "$here" rev-parse --show-toplevel)"
root="$(cd "$root" && pwd -P)"
tmp="${TMPDIR:-/tmp}"
scratch="${ALPHA_GATE_SCRATCH:-${tmp%/}/orvano-alpha-gate}"

case "${1:-}" in
  up | down) ;;
  *) fail "usage: local.sh up | down" ;;
esac

if [[ "$1" == down ]]; then
  "$here/server-up.sh" --reset --dir "$scratch/server" --project-name "$project"
  docker image rm "ghcr.io/orvanohq/orvano:$version" "ghcr.io/orvanohq/orvano-executor:$version" "ghcr.io/orvanohq/orvano-caddy:$version" >/dev/null 2>&1 || true
  rm -rf "$scratch"
  step "down: the $project stack, its volumes, the $version images and $scratch are gone"
  exit 0
fi

for tool in docker dotnet pnpm git openssl lsof; do
  command -v "$tool" >/dev/null || fail "$tool is required"
done
# ss also sees the ports of other users, which lsof without root does not.
port_taken() { # port
  if command -v ss >/dev/null; then
    [[ -n "$(ss -ltnH "sport = :$1")" ]]
  else
    lsof -nP -iTCP:"$1" -sTCP:LISTEN >/dev/null 2>&1
  fi
}
for port in 80 3100; do
  if port_taken "$port"; then fail "port $port is in use; stop what runs there first"; fi
done
mkdir -p "$scratch"
scratch="$(cd "$scratch" && pwd -P)"
case "$scratch/" in
  "$root"/*) fail "the scratch folder $scratch is inside the checkout; set ALPHA_GATE_SCRATCH elsewhere" ;;
esac
[[ ! -e "$scratch/server" ]] || fail "$scratch/server exists; run local.sh down first"

case "$(uname -s)-$(uname -m)" in
  Darwin-arm64) rid=osx-arm64 ;;
  Darwin-x86_64) rid=osx-x64 ;;
  Linux-aarch64 | Linux-arm64) rid=linux-arm64 ;;
  Linux-x86_64) rid=linux-x64 ;;
  *) fail "no CLI runtime identifier for $(uname -s) $(uname -m)" ;;
esac

step "building the three images of the stack as $version (from $root)"
(cd "$root" && POSTGRES_PASSWORD=unused ORVANO_EXECUTOR_TOKEN=unused ORVANO_VERSION="$version" \
  docker compose -f deploy/compose.yaml -f deploy/compose.build.yaml build orvano orvano-executor caddy)

step "writing the deploy bundle"
rm -rf "$scratch/bundle" && "$root/.github/scripts/release-bundle.sh" "$version" "$scratch/bundle"

step "packing the npm package"
(cd "$root" && pnpm --filter orvano build >/dev/null)
rm -rf "$scratch/stamp" "$scratch/npm"
"$root/.github/scripts/release-stamp.sh" "$version" "$scratch/stamp"
mkdir -p "$scratch/npm"
(cd "$scratch/stamp/npm/orvano" && pnpm pack --pack-destination "$scratch/npm" >/dev/null)
tgz="$scratch/npm/orvano-$version.tgz"
[[ -f "$tgz" ]] || fail "pnpm pack wrote no $tgz"

step "publishing the CLI for $rid"
rm -rf "$scratch/cli"
dotnet publish "$root/cli/Orvano.Cli" -c Release -r "$rid" -p:Version="$version" -o "$scratch/cli" >/dev/null
cli="$scratch/cli/orvano"
[[ -x "$cli" ]] || fail "dotnet publish wrote no $cli"

"$here/server-up.sh" "$version" --bundle "$scratch/bundle/orvano-deploy-$version.tar.gz" --domain http://localhost \
  --project-name "$project" --dir "$scratch/server"

cat <<EOF

Local stack up. Run the gate from $root:

  ORVANO_GATE_SETUP_TOKEN=<the token above> node tools/alpha-gate/src/gate.ts run --url http://localhost \\
    --version $version --cli $cli --sdk $tgz --flutter-sdk $scratch/stamp/dart \\
    --digests $scratch/server/digests.txt

Then: tools/alpha-gate/local.sh down
EOF
