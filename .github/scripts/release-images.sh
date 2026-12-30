#!/usr/bin/env bash
# The release images (spec 0096): their one list, the attestation check, the promotion by digest (spec 0029, AC-8)
# and the cosign signatures on the promoted digests.
#
#   release-images.sh list                            the six image names, one per line
#   release-images.sh digest <ref>                    the index digest of <ref>
#   release-images.sh attestations <ref>              checks <ref> holds amd64 and arm64, each with an SBOM and provenance
#   release-images.sh promote <sha> <version> <tag>…  points every tag at the candidate sha-<sha>, then checks it
#   release-images.sh sign <version>                  signs each image's <version> digest (skips one already signed)
#   release-images.sh verify <version>                checks each image's <version> digest is signed by this workflow
#
# REGISTRY (default ghcr.io/orvanohq) prefixes every image; the dry run uses a registry on the runner, and
# RELEASE_IMAGES (space separated) narrows promote, sign and verify to the images a dry run leg built. Signing is
# keyless (the job's OIDC token, Sigstore's Fulcio and Rekor) unless RELEASE_SIGN_KEY and RELEASE_SIGN_PUB name a
# key pair, which only the dry run does: then nothing reaches a transparency log. The registry is read only through
# `docker buildx imagetools` and signatures are made only through `cosign`, so the tests run this against fakes.
set -euo pipefail

fail() { printf 'release-images: %s\n' "$*" >&2; exit 1; }

all_images=(orvano orvano-executor orvano-caddy orvano-runtime-node22 orvano-runtime-dart3 orvano-runtime-dotnet10)
images=("${all_images[@]}")
registry="${REGISTRY:-ghcr.io/orvanohq}"
issuer="https://token.actions.githubusercontent.com"
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"

# RELEASE_IMAGES narrows promote, sign and verify to some of the six (a dry run leg has built only its own image).
if [[ -n "${RELEASE_IMAGES:-}" ]]; then
  read -r -a images <<<"$RELEASE_IMAGES"
  for image in "${images[@]}"; do
    [[ " ${all_images[*]} " == *" $image "* ]] || fail "RELEASE_IMAGES names an unknown image: $image"
  done
fi

# Says what happened, and adds it to the job summary in a workflow.
summary() {
  printf '%s\n' "$*"
  if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then printf -- '- %s\n' "$*" >>"$GITHUB_STEP_SUMMARY"; fi
}

# The repository part of a reference: without @digest, and without :tag (a registry host may carry a :port).
repo_of() {
  local ref="${1%%@*}"
  [[ "${ref##*/}" == *:* ]] && ref="${ref%:*}"
  printf '%s' "$ref"
}

digest_of() {
  local digest
  digest="$(docker buildx imagetools inspect "$1" --format '{{json .Manifest}}' 2>/dev/null | jq -r '.digest // empty' 2>/dev/null)" || true
  [[ "$digest" =~ ^sha256:[0-9a-f]{64}$ ]] || return 1
  printf '%s' "$digest"
}

# The certificate identity of a keyless signature from this repository's release workflow for one tag.
identity() { printf 'https://github.com/%s/.github/workflows/release.yml@refs/tags/v%s' "${GITHUB_REPOSITORY:-orvanohq/orvano}" "$1"; }

# Each platform image has exactly one attestation manifest, holding an SPDX SBOM and SLSA provenance (AC-1).
check_attestations() {
  local ref="$1" repo raw platform arch count image att types
  repo="$(repo_of "$ref")"
  raw="$(docker buildx imagetools inspect "$ref" --raw 2>/dev/null)" || fail "$ref: cannot read it"
  jq -e '.mediaType == "application/vnd.oci.image.index.v1+json" or .mediaType == "application/vnd.docker.distribution.manifest.list.v2+json"' \
    <<<"$raw" >/dev/null 2>&1 || fail "$ref: is not an image index"
  count="$(jq '[.manifests[] | select((.annotations["vnd.docker.reference.type"] // "") != "attestation-manifest")] | length' <<<"$raw")"
  [[ "$count" == 2 ]] || fail "$ref: holds $count platform images, expected linux/amd64 and linux/arm64"
  for platform in linux/amd64 linux/arm64; do
    arch="${platform#linux/}"
    image="$(jq -r --arg arch "$arch" '[.manifests[] | select(.platform.os == "linux" and .platform.architecture == $arch
      and (.annotations["vnd.docker.reference.type"] // "") != "attestation-manifest")] | if length == 1 then .[0].digest else "" end' <<<"$raw")"
    [[ -n "$image" ]] || fail "$ref: has no $platform image"
    att="$(jq -r --arg d "$image" '[.manifests[] | select(.annotations["vnd.docker.reference.type"] == "attestation-manifest"
      and .annotations["vnd.docker.reference.digest"] == $d)] | if length == 1 then .[0].digest else "" end' <<<"$raw")"
    [[ -n "$att" ]] || fail "$ref: the $platform image has no attestation manifest"
    types="$(docker buildx imagetools inspect "$repo@$att" --raw 2>/dev/null |
      jq -r '.layers[]?.annotations["in-toto.io/predicate-type"] // empty' 2>/dev/null)" || fail "$ref: cannot read the $platform attestations"
    grep -qx 'https://spdx.dev/Document' <<<"$types" || fail "$ref: the $platform image has no SBOM"
    grep -q '^https://slsa.dev/provenance/' <<<"$types" || fail "$ref: the $platform image has no provenance"
  done
}

promote() {
  local sha="$1" version="$2" image repo candidate existing published tag
  shift 2
  local tags=("$@") args
  [[ " ${tags[*]} " == *" $version "* ]] || fail "the tags ($*) do not include the version $version"
  for image in "${images[@]}"; do
    repo="$registry/$image"
    candidate="$(digest_of "$repo:sha-$sha")" || fail "no candidate $repo:sha-$sha"
    if existing="$(digest_of "$repo:$version")"; then
      [[ "$existing" == "$candidate" ]] ||
        fail "$repo:$version already points at $existing, not the candidate $candidate. Nothing changed."
      check_attestations "$repo:$version"
      summary "$repo:$version already published ($existing), skipped"
      continue
    fi
    args=()
    for tag in "${tags[@]}"; do args+=(-t "$repo:$tag"); done
    docker buildx imagetools create "${args[@]}" "$repo@$candidate"
    published="$(digest_of "$repo:$version")" || fail "$repo:$version is missing after the promotion"
    [[ "$published" == "$candidate" ]] || fail "$repo:$version is $published, expected $candidate"
    check_attestations "$repo:$version"
    summary "$repo: ${tags[*]} ($candidate)"
  done
}

verify_ref() { # repo@digest, version
  if [[ -n "${RELEASE_SIGN_PUB:-}" ]]; then
    cosign verify --key "$RELEASE_SIGN_PUB" --insecure-ignore-tlog=true --allow-http-registry "$1" >/dev/null
  else
    cosign verify --certificate-identity "$(identity "$2")" --certificate-oidc-issuer "$issuer" "$1" >/dev/null
  fi
}

# A registry can take a few seconds to serve a signature it just accepted (GHCR did on v0.3.0-beta.1), so a fresh one
# is checked up to six times, RELEASE_SIGN_RETRY_SECONDS (default 10) apart. Only the last try shows cosign's error.
verify_signed() { # repo@digest, version
  local try
  for try in 1 2 3 4 5; do
    if verify_ref "$1" "$2" 2>/dev/null; then return 0; fi
    echo "$1: the registry does not serve a valid signature yet (try $try of 6)"
    sleep "${RELEASE_SIGN_RETRY_SECONDS:-10}"
  done
  verify_ref "$1" "$2"
}

sign() {
  local version="$1" image repo digest ref
  if [[ -n "${RELEASE_SIGN_KEY:-}" || -n "${RELEASE_SIGN_PUB:-}" ]]; then
    [[ -n "${RELEASE_SIGN_KEY:-}" && -n "${RELEASE_SIGN_PUB:-}" ]] || fail "set both RELEASE_SIGN_KEY and RELEASE_SIGN_PUB, or neither"
  fi
  for image in "${images[@]}"; do
    repo="$registry/$image"
    digest="$(digest_of "$repo:$version")" || fail "no $repo:$version to sign"
    ref="$repo@$digest"
    if verify_ref "$ref" "$version" 2>/dev/null; then
      summary "$ref already signed, skipped"
      continue
    fi
    if [[ -n "${RELEASE_SIGN_KEY:-}" ]]; then
      cosign sign --yes --key "$RELEASE_SIGN_KEY" --use-signing-config=false --tlog-upload=false --allow-http-registry "$ref"
    else
      cosign sign --yes "$ref"
    fi
    verify_signed "$ref" "$version" || fail "$ref does not verify after signing"
    summary "$ref signed"
  done
}

verify() {
  local version="$1" image repo digest
  for image in "${images[@]}"; do
    repo="$registry/$image"
    digest="$(digest_of "$repo:$version")" || fail "no $repo:$version"
    verify_ref "$repo@$digest" "$version" || fail "$repo@$digest is not signed by $(identity "$version")"
    echo "$repo:$version ($digest) is signed"
  done
}

mode="${1:-}"
[[ $# -gt 0 ]] && shift
case "$mode" in
  list)
    [[ $# -eq 0 ]] || fail "usage: release-images.sh list"
    printf '%s\n' "${all_images[@]}"
    ;;
  digest)
    [[ $# -eq 1 ]] || fail "usage: release-images.sh digest <ref>"
    digest_of "$1" || fail "$1: no image index found"
    echo
    ;;
  attestations)
    [[ $# -eq 1 ]] || fail "usage: release-images.sh attestations <ref>"
    check_attestations "$1"
    echo "$1 holds linux/amd64 and linux/arm64, each with an SBOM and provenance"
    ;;
  promote)
    [[ $# -ge 3 ]] || fail "usage: release-images.sh promote <sha> <version> <tag>..."
    [[ "$1" =~ ^[0-9a-f]{40}$ ]] || fail "the commit must be a full 40 character SHA: $1"
    "$scripts/release-version.sh" validate "$2"
    promote "$@"
    ;;
  sign | verify)
    [[ $# -eq 1 ]] || fail "usage: release-images.sh $mode <version>"
    "$scripts/release-version.sh" validate "$1"
    "$mode" "$1"
    ;;
  *) fail "usage: release-images.sh list|digest|attestations|promote|sign|verify ..." ;;
esac
