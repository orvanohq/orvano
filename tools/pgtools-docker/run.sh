#!/bin/sh
# Runs one Postgres 17 tool in the official image with the caller's standard input and output (spec 0092, AC-8).
# Only for tests and the AppHost: the orvano image carries the tools itself under /opt/orvano/pgtools.
set -eu
tool="$1"
shift
image="${ORVANO_PGTOOLS_IMAGE:-postgres:17-bookworm}"
host="${PGHOST:-localhost}"
case "$host" in
  localhost|127.0.0.1|::1) host=host.docker.internal ;;
esac
if [ "${1:-}" = "--version" ]; then
  exec docker run --rm "$image" "$tool" --version
fi
exec docker run --rm -i --add-host=host.docker.internal:host-gateway \
  -e PGHOST="$host" -e PGPORT -e PGUSER -e PGDATABASE -e PGPASSWORD -e PGAPPNAME -e PGSSLMODE \
  "$image" "$tool" "$@"
