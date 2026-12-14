#!/usr/bin/env bash
# The golden board's server side, through the CLI as an agent would: the images bucket, then the posts table with its
# file column and rules by migration (the rules wait for the runner's approval), and the app's public values.
set -euo pipefail
printf 'NEXT_PUBLIC_ORVANO_URL=%s\nNEXT_PUBLIC_ORVANO_PROJECT=%s\n' "$ORVANO_URL" "$ORVANO_PROJECT" >>.env.local
orvano storage buckets create --name images --no-public --max-file-size 5242880 \
  --allowed-mime-types image/png --allowed-mime-types image/jpeg --allowed-mime-types image/webp --no-input \
  --rules '{"read": ["users"], "create": ["users"], "update": ["owner"], "delete": ["owner"]}'
orvano db migrate up --yes --no-input --reason "The board's posts table and its rules."
