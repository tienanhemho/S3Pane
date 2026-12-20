#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="${1:-Release}"
MODE="${2:-standalone}" # standalone | lite | trimmed
RIDS=("linux-x64" "osx-arm64" "osx-x64")

if [[ "$MODE" == "lite" ]]; then
  SELF_CONTAINED="false"
  TRIMMED="false"
  SINGLE_FILE="false"
  COMPRESS="false"
  SUFFIX="-lite"
elif [[ "$MODE" == "trimmed" ]]; then
  SELF_CONTAINED="true"
  TRIMMED="true"
  SINGLE_FILE="true"
  COMPRESS="true"
  SUFFIX="-trimmed"
else
  SELF_CONTAINED="true"
  TRIMMED="false"
  SINGLE_FILE="false"
  COMPRESS="false"
  SUFFIX=""
fi

for RID in "${RIDS[@]}"; do
  OUT_DIR="$REPO_ROOT/artifacts/S3Pane-${RID}${SUFFIX}"
  rm -rf "$OUT_DIR"
  mkdir -p "$OUT_DIR"

  echo "==> Publishing S3Pane Desktop & CLI for $RID ($MODE)..."
  dotnet publish "$REPO_ROOT/src/S3Pane.App/S3Pane.App.csproj" \
    -c "$CONFIG" -r "$RID" --self-contained "$SELF_CONTAINED" \
    -p:PublishTrimmed="$TRIMMED" -p:PublishSingleFile="$SINGLE_FILE" \
    -p:EnableCompressionInSingleFile="$COMPRESS" -p:IncludeNativeLibrariesForSelfExtract=false \
    -p:SatelliteResourceLanguages=en -p:DebugType=None -p:DebugSymbols=false -o "$OUT_DIR"

  dotnet publish "$REPO_ROOT/src/S3Pane.Cli/S3Pane.Cli.csproj" \
    -c "$CONFIG" -r "$RID" --self-contained "$SELF_CONTAINED" \
    -p:PublishTrimmed="$TRIMMED" -p:PublishSingleFile="$SINGLE_FILE" \
    -p:EnableCompressionInSingleFile="$COMPRESS" -p:IncludeNativeLibrariesForSelfExtract=false \
    -p:SatelliteResourceLanguages=en -p:DebugType=None -p:DebugSymbols=false -o "$OUT_DIR"

  find "$OUT_DIR" -type f -name '*.pdb' -delete
  chmod +x "$OUT_DIR/S3Pane" "$OUT_DIR/s3pane-cli"
  tar -czf "$REPO_ROOT/artifacts/S3Pane-${RID}${SUFFIX}.tar.gz" -C "$OUT_DIR" .
  echo "==> Created artifacts/S3Pane-${RID}${SUFFIX}.tar.gz"
done
