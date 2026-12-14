#!/usr/bin/env bash
# The golden solution's server side: the function and its invoke rule from orvano.json, then the secret from stdin.
set -euo pipefail
orvano apply --yes --no-input
printf 'hi' | orvano secrets set GREETING_PREFIX --no-input
