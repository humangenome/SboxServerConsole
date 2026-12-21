#!/usr/bin/env bash
# Tests for check-previous-tag.sh, the file beside this one, on throwaway local repositories (no network).
# The first check looks at this repository instead: a workflow or script here, not a test, has to call it.
set -uo pipefail
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CHECK="$HERE/check-previous-tag.sh"
T="$(mktemp -d)"
trap 'rm -rf -- "${T:?}"' EXIT

fails=0
pass() { echo "ok   $1"; }
fail() { echo "FAIL $1"; fails=$((fails + 1)); }

# Everything below happens in $R, the stand-in repository the last "repo" line made.
R="$T"
g() { git -C "$R" -c user.name=test -c user.email=test@example.com -c commit.gpgsign=false -c tag.gpgsign=false "$@"; }
commit() { g commit -q --allow-empty -m "$1"; }
tag() { local t; for t in "$@"; do g tag -a -m "$t" "$t"; done; }
repo() { R="$T/$1"; git init -q -b main "$R" && commit one || exit 3; }

# expect <name> <exit code wanted> <text the output must hold> -- <arguments for the check>
expect() {
  local name="$1" want="$2" text="$3" out rc; shift 4
  out="$(GIT_DIR="$R/.git" bash "$CHECK" "$@" 2>&1)"; rc=$?
  if [ "$rc" -ne "$want" ]; then fail "$name (exit $rc, wanted $want: $out)"; return; fi
  case "$out" in *"$text"*) pass "$name" ;; *) fail "$name (output: $out)" ;; esac
}

# --- this repository calls the check --------------------------------------------------------------------------------
root="$(git -C "$HERE" rev-parse --show-toplevel)"
callers="$(git -C "$root" grep -nE "^[^#]*[/\"' ]check-previous-tag\.sh" -- . ':(exclude)*check-previous-tag.sh' ':(exclude,glob)**/test-*' | cut -d: -f1,2)"
if [ -n "$callers" ]; then pass "called from $(echo $callers)"; else fail "nothing in this repository calls check-previous-tag.sh"; fi

# --- the rule -------------------------------------------------------------------------------------------------------
repo plain
tag v0.1.0
commit two
expect "built on the previous release" 0 "holds the previous release, v0.1.0" -- v0.1.1
tag v0.1.1
g checkout -q -b old v0.1.0
commit "a fix on the old line"
expect "built on the release before last: refused, and the missing one is named" 1 "the previous release, v0.1.1, is not in the history" -- v0.1.2
expect "the same, asked about by commit" 1 "v0.1.1, is not in the history" -- v0.1.2 old
expect "main at the same time is fine" 0 "v0.1.1" -- v0.1.2 main
g merge -q -s ours --no-edit v0.1.1
expect "the old line once it has merged the missing release" 0 "v0.1.1" -- v0.1.2
expect "no version" 2 "a release version is three or four numbers" --
expect "a version with words in it" 2 "a release version is three or four numbers" -- v0.1.2-rc1
expect "a commit that is not here" 2 "is not a commit" -- v0.1.2 0000000000000000000000000000000000000000

repo four-parts
tag v0.1.105
g checkout -q -b rebuild
commit "newer runtime"
expect "a four-part version is checked against the release it rebuilds" 0 "v0.1.105 " -- v0.1.105.1
tag v0.1.105.1
g checkout -q main
commit "the next version, without the rebuild"
expect "a four-part release counts: the next version must hold it" 1 "v0.1.105.1, is not in the history" -- v0.1.106

repo no-v
tag 0.2.5 0.2.6
commit two
expect "tags without a v" 0 "holds the previous release, 0.2.6" -- 0.2.7
tag 0.2.7
expect "tags without a v, built on the release before last" 1 "0.2.7, is not in the history" -- 0.2.8 0.2.6
expect "a version with a v still sees them" 1 "0.2.7, is not in the history" -- v0.2.8 0.2.6

repo order
for n in 1 2 3 4 5 6 7 8 9; do commit "c$n"; tag "v0.1.$n"; done
commit next
expect "by number, not by text: v0.1.9 is before v0.1.10" 0 "v0.1.9 " -- v0.1.10
tag v0.1.10
expect "a tag that is already made is compared with the one before it" 0 "v0.1.9 " -- v0.1.10 v0.1.10
g checkout -q -b lab v0.1.8
commit lab
tag v0.1.10-lab kit-v0.1.10 archive/v0.1.10
g checkout -q main
expect "a tag that is not a release number is not looked at" 0 "v0.1.10 " -- v0.1.11

# --- it never passes because it could not see ----------------------------------------------------------------------
mkdir "$T/bin"
printf '#!/bin/sh\n[ "$1" != for-each-ref ] || { echo "fatal: no" >&2; exit 128; }\nexec "%s" "$@"\n' "$(command -v git)" > "$T/bin/git"
chmod +x "$T/bin/git"
PATH="$T/bin:$PATH" expect "tags that can't be read" 2 "can't read the tags" -- v0.1.11

git clone -q --depth 1 "file://$R" "$T/shallow" || exit 3
R="$T/shallow"
g fetch -q --depth 1 origin 'refs/tags/*:refs/tags/*'
expect "a shallow clone, even with the tags" 2 "only part of the history" -- v0.1.11

repo no-tags
expect "no tags at all" 2 "no release tag before it was found" -- v0.1.0
tag v0.3.0
expect "no tag below the version" 2 "no release tag before it was found" -- v0.2.0

repo broken-tag
tag v0.1.0 v0.1.1
echo "not a commit" > "$R/.git/refs/tags/v0.1.1"
expect "one tag that can't be read" 2 "can't read every tag" -- v0.1.2

R="$T/nothing-here"
expect "not a repository" 2 "can't read a repository" -- v0.1.1

if [ "$fails" -eq 0 ]; then echo "PASSED: check-previous-tag"; else echo "FAILED: check-previous-tag, $fails"; fi
[ "$fails" -eq 0 ]
