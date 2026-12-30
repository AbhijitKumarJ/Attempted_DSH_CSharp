#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.."

EXAMPLE_REL="examples/01-default-unconfigured"
BIN="./artifacts/aot/dsh"
export DSH_HOME="$EXAMPLE_REL/dsh-home"
mkdir -p "$DSH_HOME"
unset DSH_PROVIDER OPENAI_API_KEY ANTHROPIC_API_KEY DEEPSEEK_API_KEY

LOG="$EXAMPLE_REL/run.log"
DUMP="$EXAMPLE_REL/config.dump.yml"

CMD=("$BIN" --profile sdk --dump-config)
{
  echo "timestamp: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "example: 01-default-unconfigured"
  echo "DSH_HOME: $DSH_HOME"
  echo "DSH_PROVIDER: <unset>"
  echo "command: ${CMD[*]}"
  echo "---"
} > "$LOG"

"${CMD[@]}" > "$DUMP" 2>> "$LOG"
echo "exit_code: $?" >> "$LOG"

if grep -qE "llm-deepseek|deepseek-official|llm-openai-compatible|llm-anthropic-compatible" "$DUMP"; then
  echo "check: FAIL (unexpected provider mounted by default)" >> "$LOG"
  exit 1
else
  echo "check: OK (no implicit provider mounted in default sdk profile)" >> "$LOG"
fi

# Verify live unconfigured initialize fails loudly with actionable message
INIT_MSG='{"jsonrpc":"2.0","id":"1","method":"initialize","params":{"cwd":"'"$EXAMPLE_REL"'","provider":"unconfigured","model":"thinkingmachines/inkling-2-mini"}}'
{
  echo "probe_command: (printf '%s\n' '<initialize>'; sleep 1) | $BIN --profile sdk"
  echo "probe_output:"
  (printf '%s\n' "$INIT_MSG"; sleep 1) | timeout 10 "$BIN" --profile sdk 2>&1 || true
} >> "$LOG"
