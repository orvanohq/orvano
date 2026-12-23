#!/usr/bin/env bash
# Prints the opening of a GitHub Release's notes (spec 0102, AC-2); GitHub adds the list of changes below it. The
# links go to main: the pages there are corrected right after a release (beta-texts.py), and the tag's copies are not.
#
#   release-notes.sh <version>
#
# Tests: .github/scripts/release-test.sh; FeedbackLinkTests checks the address.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
version="${1:?usage: release-notes.sh <version>}"
"$here/release-version.sh" validate "$version"

docs="https://github.com/orvanohq/orvano/blob/main/website/src/content/docs/docs"
if [[ "$version" == *-* ]]; then
  kind="A prerelease: anything may still change before the first stable version. "
else
  kind=""
fi
cat <<NOTES
Orvano $version. ${kind}The server images, the CLI and every SDK of this release carry this one version; use them together.

- **A new server**: [Install on a server]($docs/start/install.mdx).
- **A server you have**: [Update the CLI on it, then run \`sudo orvano server upgrade\`]($docs/operate/upgrades.mdx#upgrade-a-server).
- **What may break**: [Versions and compatibility]($docs/operate/compatibility.mdx#breaking-changes).
- **What is missing**: [Known gaps]($docs/start/known-gaps.mdx).
- **Something is wrong?** [Tell us](https://github.com/orvanohq/orvano/issues/new/choose). A security problem goes [here, in private](https://github.com/orvanohq/orvano/security/advisories/new).
NOTES
