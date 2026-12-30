#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.."

EXAMPLE_REL="examples/07-acp-stdio"
BIN="./artifacts/aot/dsh"
REQ_FILE="$EXAMPLE_REL/requests.jsonl"
export DSH_HOME="$EXAMPLE_REL/dsh-home"
mkdir -p "$DSH_HOME"
unset DSH_PROVIDER OPENAI_API_KEY ANTHROPIC_API_KEY DEEPSEEK_API_KEY

LOG="$EXAMPLE_REL/run.log"
DUMP="$EXAMPLE_REL/config.dump.yml"

DUMP_CMD=("$BIN" --profile acp --dump-config)
{
  echo "timestamp: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "example: 07-acp-stdio"
  echo "DSH_HOME: $DSH_HOME"
  echo "requests_file: $REQ_FILE"
  echo "dump_command: ${DUMP_CMD[*]}"
  echo "---"
} > "$LOG"

"${DUMP_CMD[@]}" > "$DUMP" 2>> "$LOG"
echo "dump_exit_code: $?" >> "$LOG"

ACP_CMD=("$BIN" --profile acp)
{
  echo "acp_command: (cat $REQ_FILE; sleep 1) | ${ACP_CMD[*]}"
  echo "requests:"
  cat "$REQ_FILE"
  echo "responses:"
} >> "$LOG"

RESP="$( (cat "$REQ_FILE"; sleep 1) | timeout 10 "${ACP_CMD[@]}" 2>> "$LOG" || true )"
echo "$RESP" >> "$LOG"

if echo "$RESP" | grep -q '"protocolVersion":1' && echo "$RESP" | grep -q '"sessions"'; then
  echo "check: OK (ACP initialize and session/list succeeded)" >> "$LOG"
else
  echo "check: FAIL (missing expected ACP JSON-RPC responses)" >> "$LOG"
  exit 1
fi
