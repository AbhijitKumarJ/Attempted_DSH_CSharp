#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.."

EXAMPLE_REL="examples/05-context-workspace-presets"
BIN="./artifacts/aot/dsh"
export DSH_HOME="$EXAMPLE_REL/dsh-home"
mkdir -p "$DSH_HOME"

LOG="$EXAMPLE_REL/run.log"
DUMP="$EXAMPLE_REL/config.dump.yml"

CMD=(
  "$BIN" --profile sdk
  --patch context.patch.yml
  --patch workspace-tools.patch.yml
  --patch presets.patch.yml
  --dump-config
)
{
  echo "timestamp: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "example: 05-context-workspace-presets"
  echo "DSH_HOME: $DSH_HOME"
  echo "command: ${CMD[*]}"
  echo "---"
} > "$LOG"

"${CMD[@]}" > "$DUMP" 2>> "$LOG"
echo "dump_exit_code: $?" >> "$LOG"

for row in working-directory-context progress-updates latest-reminder workspace session-title session-query session-environment tool-session-list tool-session-control agent-instructions command-compact skill-filesystem sdk-preset; do
  if ! grep -q "id: $row" "$DUMP"; then
    echo "check: FAIL (missing row id: $row)" >> "$LOG"
    exit 1
  fi
done
echo "check: OK (all 13 context, workspace, and preset rows composed)" >> "$LOG"
