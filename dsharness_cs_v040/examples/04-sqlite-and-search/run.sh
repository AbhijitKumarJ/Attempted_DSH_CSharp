#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.."

EXAMPLE_REL="examples/04-sqlite-and-search"
BIN="./artifacts/aot/dsh"
export DSH_HOME="$EXAMPLE_REL/dsh-home"
mkdir -p "$DSH_HOME"

LOG="$EXAMPLE_REL/run.log"
DUMP="$EXAMPLE_REL/config.dump.yml"

CMD=("$BIN" --profile sdk --patch sqlite.patch.yml --patch search.patch.yml --dump-config)
{
  echo "timestamp: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "example: 04-sqlite-and-search"
  echo "DSH_HOME: $DSH_HOME"
  echo "command: ${CMD[*]}"
  echo "---"
} > "$LOG"

"${CMD[@]}" > "$DUMP" 2>> "$LOG"
echo "dump_exit_code: $?" >> "$LOG"

BOOT_CMD=("$BIN" --profile sdk --patch sqlite.patch.yml --patch search.patch.yml)
{
  echo "boot_command: sleep 1 | ${BOOT_CMD[*]}"
  sleep 1 | timeout 10 "${BOOT_CMD[@]}" >> "$LOG" 2>&1 || true
  echo "boot_exit_code: $?"
  echo "dsh_home_contents:"
  ls -la "$DSH_HOME"
} >> "$LOG"
