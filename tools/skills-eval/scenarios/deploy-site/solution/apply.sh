#!/usr/bin/env bash
# The golden solution's deploy: the site with its public variable, then the build, straight to production.
set -euo pipefail
site="hello-$ORVANO_EVAL_ID"
orvano sites create --name "$site" --env-production '{"GREETING": "hello-eval"}' --no-input
pnpm install
pnpm build
orvano sites deploy dist --site "$site" --spa --prod --no-input
