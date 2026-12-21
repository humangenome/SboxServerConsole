#!/usr/bin/env bash
# A release must hold the release before it. This refuses a version unless the previous release tag is
# in the history of the commit being released, and it names that tag.
#
# Why: a release built on the release before last looks fine and quietly takes back the last one's fixes.
#
# Usage: check-previous-tag.sh <version as it will be tagged: v0.2.8 or 0.2.8> [<commit>, default HEAD]
#
# It checks the repository it is in, from any folder. It only reads, and the new tag does not have to exist yet.
#
# The previous release tag is the highest one below the new version, by number:
#   - three or four numbers, with or without a v. Pre-releases count, they are tagged the same way.
#   - a four-part tag (v0.1.105.1) counts: it is a rebuild that went out, so the next release must hold it.
#   - any other tag (v0.1.9-lab, kit-v0.1.4) is not a release and is not looked at.
#
# It never passes because it could not see. A shallow clone, tags that can't be read and "no earlier release
# tag" are refusals too, so a CI checkout needs the whole history and the tags (actions/checkout: fetch-depth: 0).
#
# Exit: 0 the previous release is there, 1 it is missing, 2 it could not be checked.
set -euo pipefail
export LC_ALL=C
cd "$(dirname "${BASH_SOURCE[0]}")"

version="${1:-}"
commit="${2:-HEAD}"

cannot() { echo "REFUSED ${version:-(no version)}: $1" >&2; exit 2; }

[[ "$version" =~ ^v?([0-9]+(\.[0-9]+){2,3})$ ]] || cannot "a release version is three or four numbers, like v0.2.8"
new="${BASH_REMATCH[1]}"

shallow="$(git rev-parse --is-shallow-repository 2>&1)" || cannot "git can't read a repository here ($shallow)"
[[ "$shallow" == false ]] || cannot "this clone holds only part of the history. Get all of it: git fetch --unshallow --tags, or fetch-depth: 0 in CI"
head="$(git rev-parse -q --verify "${commit}^{commit}")" || cannot "$commit is not a commit in this repository"
tags="$(git for-each-ref --format='%(refname:strip=2)' refs/tags 2>&1)" || cannot "git can't read the tags ($tags)"
# A tag name never holds a space, so a line with one is git saying it skipped a tag.
[[ "$tags" != *" "* ]] || cannot "git can't read every tag ($(grep ' ' <<< "$tags" | head -n 1))"

# "number tag" for every release tag but this version's own, put in order with the new number. Then the tag before it.
prev="$(sed -nE 's/^v?([0-9]+(\.[0-9]+){2,3})$/\1 &/p' <<< "$tags" \
  | awk -v new="$new" '$1 != new { print } END { print new }' \
  | sort -k1,1V \
  | awk -v new="$new" '$1 == new { found = 1 } !found { tag = $2 } END { print tag }')"
[[ -n "$prev" ]] || cannot "no release tag before it was found. Get this repository's tags (git fetch --tags) or check the version"

rc=0
git merge-base --is-ancestor "refs/tags/$prev" "$head" || rc=$?
case "$rc" in
  0) echo "OK: $version holds the previous release, $prev ($head)" ;;
  1) echo "REFUSED $version: the previous release, $prev, is not in the history of $head. Merge $prev in and build $version again" >&2; exit 1 ;;
  *) cannot "git can't compare $head with the previous release, $prev" ;;
esac
