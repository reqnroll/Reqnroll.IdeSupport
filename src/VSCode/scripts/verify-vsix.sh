#!/usr/bin/env bash
# ---------------------------------------------------------------------------
# verify-vsix.sh — Check what a packaged VS Code extension holds.
#
# Usage:
#   ./scripts/verify-vsix.sh <path-to-vsix>
#
# An installed extension needs the bundled test logger and MTP reporter, which
# are produced outside vscode:prepublish; without them vsce still packages
# successfully and only test outcomes stop working. Development hosts load both
# from the source tree, so this is the check that notices.
#
# Also fails when development-only files that .vscodeignore excludes are in the
# package. Reports every problem before exiting with 1.
# ---------------------------------------------------------------------------
set -euo pipefail

VSIX="${1:?usage: verify-vsix.sh <path-to-vsix>}"
ENTRIES="$(unzip -Z1 "$VSIX")"
STATUS=0

require() {
  if ! grep -Eq "$1" <<<"$ENTRIES"; then
    echo "::error::VSIX is missing $2"
    STATUS=1
  fi
}

forbid() {
  if grep -Eq "$1" <<<"$ENTRIES"; then
    echo "::error::VSIX contains $2, for example $(grep -Em1 "$1" <<<"$ENTRIES")"
    STATUS=1
  fi
}

require '^extension/out/extension\.js$' 'the extension bundle (out/extension.js)'
require '^extension/testlogger/Reqnroll\.IdeSupport\.TestLogger\.dll$' 'the VSTest logger (testlogger/)'
require '^extension/testlogger/Reqnroll\.IdeSupport\.TestReporter\.Common\.dll$' "the VSTest logger's TestReporter.Common assembly (testlogger/)"
require '^extension/mtpreporter/Reqnroll\.IdeSupport\.TestReporter\.MTP\.targets$' 'the MTP reporter targets file (mtpreporter/)'
require '^extension/mtpreporter/ReporterSource/.+\.cs$' "the MTP reporter's sources (mtpreporter/ReporterSource/)"

forbid '^extension/out/test/' 'compiled tests'
forbid '^extension/out/.+(\.d\.ts|\.map)$' 'type declarations or source maps'
forbid '^extension/eslint\.config\.mjs$' 'the ESLint configuration'

if [ "$STATUS" -eq 0 ]; then
  echo "VSIX contents OK: $VSIX"
fi
exit "$STATUS"
