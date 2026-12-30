#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.."

EXAMPLE_REL="examples/06-headless-ptc"
BIN="./artifacts/aot/dsh"
export DSH_HOME="$EXAMPLE_REL/dsh-home"
export DSH_MODEL="thinkingmachines/inkling-2-mini"
mkdir -p "$DSH_HOME"

LOG="$EXAMPLE_REL/run.log"
DUMP="$EXAMPLE_REL/config.dump.yml"

CMD=("$BIN" --profile headless --provider openai --patch ptc.patch.yml --dump-config)
{
  echo "timestamp: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "example: 06-headless-ptc"
  echo "DSH_HOME: $DSH_HOME"
  echo "DSH_MODEL: $DSH_MODEL"
  echo "OPENAI_BASE_URL: ${OPENAI_BASE_URL:+<redacted>}${OPENAI_BASE_URL:-<not set>}"
  echo "OPENAI_API_KEY: ${OPENAI_API_KEY:+<redacted>}${OPENAI_API_KEY:-<not set>}"
  echo "command: ${CMD[*]}"
  echo "---"
} > "$LOG"

"${CMD[@]}" > "$DUMP" 2>> "$LOG"
echo "dump_exit_code: $?" >> "$LOG"

if [[ "${1:-}" == "--live" ]]; then
  ENV_FILE="examples/.env"
  if [[ ! -f "$ENV_FILE" ]]; then
    echo "error: missing $ENV_FILE (copy examples/.env.example to examples/.env)" | tee -a "$LOG"
    exit 1
  fi
  set -a
  # shellcheck disable=SC1090
  source "$ENV_FILE"
  set +a
  export DSH_MODEL="thinkingmachines/inkling-2-mini"
  if [[ -z "${OPENAI_BASE_URL:-}" ]]; then
    echo "error: OPENAI_BASE_URL must be set in examples/.env" | tee -a "$LOG"
    exit 1
  fi
  LIVE_CMD=("$BIN" --profile headless --provider openai --patch ptc.patch.yml "Reply with exactly OK.")
  {
    echo "live_command: ${LIVE_CMD[*]}"
    echo "live_OPENAI_BASE_URL: ${OPENAI_BASE_URL:+<redacted>}${OPENAI_BASE_URL:-<not set>}"
    echo "live_OPENAI_API_KEY: ${OPENAI_API_KEY:+<redacted>}${OPENAI_API_KEY:-<not set>}"
    echo "live_DSH_MODEL: $DSH_MODEL"
    echo "live_output:"
  } >> "$LOG"
  "${LIVE_CMD[@]}" >> "$LOG" 2>&1
  echo "live_exit_code: $?" >> "$LOG"
else
  echo "mode: offline dump-config (pass --live after creating examples/.env to call $DSH_MODEL)" >> "$LOG"
fi
