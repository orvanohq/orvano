#!/usr/bin/env bash
# The golden solution's server side: apply the migration, then write the row types.
set -euo pipefail
orvano db migrate up --yes --no-input
orvano types --lang ts --out lib/orvano-types.ts
