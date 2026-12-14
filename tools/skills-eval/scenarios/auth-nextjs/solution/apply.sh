#!/usr/bin/env bash
# The golden solution's configuration: the two public values the skill names, written before the build.
set -euo pipefail
printf 'NEXT_PUBLIC_ORVANO_URL=%s\nNEXT_PUBLIC_ORVANO_PROJECT=%s\n' "$ORVANO_URL" "$ORVANO_PROJECT" >>.env.local
