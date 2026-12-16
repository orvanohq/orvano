#!/usr/bin/env bash
# Checks the Sigstore bundle actions/attest made for a release and keeps it as a release asset (spec 0096, AC-5):
#
#   release-attest.sh <version> <bundle file> <release dir>   ->   <release dir>/orvano-<version>.sigstore.json
#
# The bundle must hold exactly one SLSA provenance statement whose subjects are exactly the files SHA256SUMS lists
# plus SHA256SUMS itself, each with the SHA-256 of the file in <release dir>. Reads nothing but the two inputs.
set -euo pipefail

fail() { printf 'release-attest: %s\n' "$*" >&2; exit 1; }
sha256() { if command -v sha256sum >/dev/null; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi; }

[[ $# -eq 3 ]] || fail "usage: release-attest.sh <version> <bundle file> <release dir>"
version="$1" bundle="$2" dir="$3"
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
"$scripts/release-version.sh" validate "$version"
[[ -f "$bundle" ]] || fail "no bundle at '$bundle'"
[[ -f "$dir/SHA256SUMS" ]] || fail "no SHA256SUMS in $dir"

count="$(jq -s 'length' "$bundle" 2>/dev/null)" || fail "the bundle is not JSON"
[[ "$count" == 1 ]] || fail "the bundle holds $count entries, expected one"
payload="$(jq -r '.dsseEnvelope.payload // empty' "$bundle")"
[[ -n "$payload" ]] || fail "the bundle has no DSSE envelope"
statement="$(printf '%s' "$payload" | base64 -d 2>/dev/null)" || fail "the bundle's payload is not base64"
jq -e '.predicateType | startswith("https://slsa.dev/provenance/")' <<<"$statement" >/dev/null 2>&1 ||
  fail "the statement is not SLSA provenance"

want="$( (awk '{ print $2 }' "$dir/SHA256SUMS"; echo SHA256SUMS) | sort)"
got="$(jq -r '.subject[].name' <<<"$statement" | sort)"
[[ "$got" == "$want" ]] || fail "the subjects are not the files SHA256SUMS lists plus SHA256SUMS:"$'\n'"$got"
while IFS= read -r name; do
  [[ -f "$dir/$name" ]] || fail "no $name in $dir"
  digest="$(jq -r --arg n "$name" '.subject[] | select(.name == $n) | .digest.sha256' <<<"$statement")"
  [[ "$digest" == "$(sha256 "$dir/$name")" ]] || fail "the subject $name does not match the file"
done <<<"$want"

cp "$bundle" "$dir/orvano-$version.sigstore.json"
echo "Kept the attestation bundle as orvano-$version.sigstore.json ($(wc -l <<<"$want" | tr -d ' ') subjects)"
