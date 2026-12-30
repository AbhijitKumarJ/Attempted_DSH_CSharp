#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

for dir in \
  01-default-unconfigured \
  02-openai-compatible \
  03-anthropic-compatible \
  04-sqlite-and-search \
  05-context-workspace-presets \
  06-headless-ptc \
  07-acp-stdio; do
  echo "=== Running example: $dir ==="
  bash "$SCRIPT_DIR/$dir/run.sh"
done

echo "All offline examples completed. Inspect config.dump.yml and run.log inside each example folder."
