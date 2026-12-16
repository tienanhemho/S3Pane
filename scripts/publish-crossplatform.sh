#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${1:-Release}"
RIDS=("linux-x64" "osx-arm64" "osx-x64")

for RID in "${RIDS[@]}"; do
  OUT_DIR="$REPO_ROOT/artifacts/S3Desk-$RID"
  rm -rf "$OUT_DIR"
  mkdir -p "$OUT_DIR"

  echo "==> Publishing S3Desk Desktop & CLI for $RID..."
  dotnet publish "$REPO_ROOT/src/S3Desk.App/S3Desk.App.csproj" \
    -c "$CONFIG" -r "$RID" --self-contained true \
    -p:DebugType=None -p:DebugSymbols=false -o "$OUT_DIR"

  dotnet publish "$REPO_ROOT/src/S3Desk.Cli/S3Desk.Cli.csproj" \
    -c "$CONFIG" -r "$RID" --self-contained true -p:PublishSingleFile=true \
    -p:DebugType=None -p:DebugSymbols=false -o "$OUT_DIR"

  tar -czf "$REPO_ROOT/artifacts/S3Desk-$RID.tar.gz" -C "$OUT_DIR" .
  echo "==> Created artifacts/S3Desk-$RID.tar.gz"
done
