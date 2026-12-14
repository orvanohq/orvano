#!/usr/bin/env bash
# The golden fix: the read rule names owners. An agent token without admin sends it to a person's approval, so wait
# for the report to count the orders once it is approved and applied.
set -euo pipefail
pnpm install
orvano db migrate up --yes --no-input --reason "Owners must read their own orders; the read rule named guests only." || true
for _ in $(seq 1 45); do
  if pnpm -s run report 2>/dev/null | grep -qx 'orders: 3'; then exit 0; fi
  sleep 2
done
echo "the report never printed orders: 3" >&2
exit 1
