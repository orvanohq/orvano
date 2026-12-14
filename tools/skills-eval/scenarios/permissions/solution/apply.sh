#!/usr/bin/env bash
# The golden solution's server side: the notes rules by migration, then the avatars bucket with its rules.
set -euo pipefail
orvano db migrate up --yes --no-input
orvano storage buckets create --name avatars --public --no-input \
  --rules '{"read": ["any"], "create": ["users"], "update": [], "delete": ["owner"]}'
