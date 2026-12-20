#!/usr/bin/env bash
# Prints the text of a release page: that version's CHANGELOG section, the downloads
# and how to update.
#
#   tools/ci/release-notes.sh v1.2.3 > release_notes.md
#
# The release page is made by hand as a draft, with this text, before the tag is pushed.
# release.yml runs the same script and only fills a draft whose text matches.

set -euo pipefail

tag="${1:-}"
pattern='^v[0-9]+\.[0-9]+\.[0-9]+$'
if [[ ! "${tag}" =~ ${pattern} ]]; then
    echo "usage: $0 v1.2.3" >&2
    exit 2
fi
version="${tag#v}"

cd "$(dirname -- "${BASH_SOURCE[0]}")/../.."

section="$(awk -v t="${version}" '
  /^## \[/ {
    if (capture) exit
    if (index($0, "## [" t "]") == 1) { capture = 1; next }
  }
  capture { print }
' CHANGELOG.md)"
if [[ -z "${section//[[:space:]]/}" ]]; then
    echo "No CHANGELOG section found for ${tag}" >&2
    exit 1
fi

cat <<EOF
## What's in this release
${section}

## Download

- Windows (x64): \`SboxServerConsole.exe\` (single file) or \`SboxServerConsole-win-x64.zip\` (the program, scripts and examples)
- Linux (x64): \`SboxServerConsole-linux-x64.tar.gz\` (the program, examples and a systemd unit)
- \`SHA256SUMS\` lists the SHA-256 of every file above.

## Install or update

Put the program next to your s&box dedicated server and start it as the [README](https://github.com/HumanGenome/SboxServerConsole#install) shows. Replacing the program keeps your bans, whitelist, scheduled jobs and audit log, because they live in the files your config names.

Hosting: [SurvivalServers.com](https://www.survivalservers.com/services/game_servers/sbox/?utm_source=github&utm_medium=release&utm_campaign=sbox_console_v${version//./_}) runs SboxServerConsole for you.
EOF
