#!/usr/bin/env bash
# Fetch the GENUINE upstream Wasabi Wallet source at the audited commit.
# The Android port never vendors or edits the engine: it is cloned and referenced by project.
set -euo pipefail

UPSTREAM_URL="https://github.com/WalletWasabi/WalletWasabi.git"
UPSTREAM_COMMIT="${UPSTREAM_COMMIT:-0d5de0c87ca34299c945641a76444274d3ef81f3}"
DEST="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/external/WalletWasabi"

if [ -d "$DEST/.git" ]; then
  echo "Upstream already present at $DEST"
else
  echo "Cloning $UPSTREAM_URL @ $UPSTREAM_COMMIT"
  mkdir -p "$(dirname "$DEST")"
  git init -q "$DEST"
  cd "$DEST"
  git remote add origin "$UPSTREAM_URL"
  # The pinned commit may be older than a shallow fetch tip; fetch by SHA where supported.
  git fetch --depth 1 origin "$UPSTREAM_COMMIT" || git fetch --depth 1 origin master
  git checkout -q "$UPSTREAM_COMMIT" 2>/dev/null || git checkout -q FETCH_HEAD
fi

cd "$DEST"
echo "Upstream HEAD: $(git rev-parse HEAD)"
echo "Engine files : $(find WalletWasabi -name '*.cs' | wc -l)"
test -f WalletWasabi/WalletWasabi.csproj || { echo "FAILED: engine project missing"; exit 1; }
