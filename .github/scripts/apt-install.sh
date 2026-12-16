#!/usr/bin/env bash
# Installs Ubuntu packages on a GitHub hosted runner: .github/scripts/apt-install.sh <package>...
#
# The runner images add Microsoft's apt repository (packages.microsoft.com), which none of the packages CI installs
# come from. On the Ubuntu 26.04 image (20261214.36) it answers 403 "no longer signed" from time to time, and one
# failing source fails the whole apt-get update, so the script removes every source that points there first. apt
# retries a failed fetch three times.
set -euo pipefail

(($# > 0)) || {
  echo "usage: $0 <package>..." >&2
  exit 2
}

shopt -s nullglob
for source in /etc/apt/sources.list.d/*.list /etc/apt/sources.list.d/*.sources; do
  if grep -q 'packages\.microsoft\.com' "$source"; then
    sudo rm -f "$source"
    echo "Removed $source, which points at packages.microsoft.com"
  fi
done

sudo apt-get -o Acquire::Retries=3 update -q
sudo apt-get -o Acquire::Retries=3 install -yq --no-install-recommends "$@"
