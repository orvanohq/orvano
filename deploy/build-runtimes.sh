#!/usr/bin/env bash
# Builds the three function runtime images locally (spec 0055, AC-17), tagged with this checkout's version, so the
# executor can build functions without pulling them. Usage: deploy/build-runtimes.sh [registry] [runtime...]
#   registry  where the tags point (default orvano-dev, the AppHost's registry; use ghcr.io/orvanohq for Compose)
#   runtime   node22, dart3 or dotnet10 (default: all three)
# Run it from anywhere; the build context is the repo root.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
registry="${1:-orvano-dev}"
shift || true
runtimes=("$@")
if [[ ${#runtimes[@]} -eq 0 ]]; then
  runtimes=(node22 dart3 dotnet10)
fi

version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/Directory.Build.props" | head -n 1)"
if [[ -z "$version" ]]; then
  echo "Could not read <Version> from Directory.Build.props." >&2
  exit 1
fi

for runtime in "${runtimes[@]}"; do
  case "$runtime" in
    node22 | dart3 | dotnet10) ;;
    *)
      echo "Unknown runtime '$runtime': use node22, dart3 or dotnet10." >&2
      exit 1
      ;;
  esac

  image="$registry/orvano-runtime-$runtime:$version"
  echo "Building $image"
  docker build --file "$root/deploy/orvano-runtime-$runtime.Dockerfile" --build-arg "VERSION=$version" --tag "$image" "$root"
done
