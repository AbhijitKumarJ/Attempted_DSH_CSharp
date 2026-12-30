# Examples (`artifacts/aot/dsh`)

Self-contained examples exercising the published NativeAOT binary (`../artifacts/aot/dsh`) across different profiles, providers, and opt-in patch overlays.

## Isolation & Logging Guarantees

- Every example sets `DSH_HOME="examples/<name>/dsh-home"` inside its own folder — **no `~/.dsh` directory is ever created or read**.
- Every run writes two inspection files inside the example folder:
  - `config.dump.yml` — the exact composed plugin tree from `--dump-config`.
  - `run.log` — timestamp, exact command line executed, sanitized environment (secret keys redacted), exit code, and output summary.
- Live API examples default strictly to model **`thinkingmachines/inkling-2-mini`**.

## Running Offline Examples (No API Key Needed)

```bash
bash examples/run-all.sh
```

Or run any single example directly:

```bash
bash examples/01-default-unconfigured/run.sh
bash examples/02-openai-compatible/run.sh
bash examples/03-anthropic-compatible/run.sh
bash examples/04-sqlite-and-search/run.sh
bash examples/05-context-workspace-presets/run.sh
bash examples/06-headless-ptc/run.sh
bash examples/07-acp-stdio/run.sh
```

## Running Against a Live Endpoint (`thinkingmachines/inkling-2-mini`)

1. Copy `.env.example` to `examples/.env` (gitignored):
   ```bash
   cp examples/.env.example examples/.env
   ```
2. Fill in the endpoint URL and API key for the format you want to test (leave `DSH_MODEL=thinkingmachines/inkling-2-mini`):
   - `OPENAI_BASE_URL` and `OPENAI_API_KEY` (for `02-openai-compatible` and `06-headless-ptc`)
   - `ANTHROPIC_BASE_URL` and `ANTHROPIC_API_KEY` (for `03-anthropic-compatible`)
3. Run with `--live`:
   ```bash
   bash examples/02-openai-compatible/run.sh --live
   bash examples/03-anthropic-compatible/run.sh --live
   bash examples/06-headless-ptc/run.sh --live
   ```

| Example | Configuration Demonstrated |
| --- | --- |
| `01-default-unconfigured` | Default `sdk` profile with no provider mounted (proves fail-closed behavior and zero hidden provider defaults). |
| `02-openai-compatible` | `sdk` + `--provider openai` (Chat Completions format, model `thinkingmachines/inkling-2-mini`). |
| `03-anthropic-compatible` | `sdk` + `--provider anthropic` (Messages API format, model `thinkingmachines/inkling-2-mini`). |
| `04-sqlite-and-search` | `sdk` + `sqlite.patch.yml` + `search.patch.yml` (disables JSONL default row and initializes local `dsh-home/sessions.sqlite`). |
| `05-context-workspace-presets` | `sdk` + `context.patch.yml` + `workspace-tools.patch.yml` + `presets.patch.yml`. |
| `06-headless-ptc` | `headless` + `--provider openai` + `ptc.patch.yml` (model `thinkingmachines/inkling-2-mini`). |
| `07-acp-stdio` | `acp` profile driven offline by static ACP v1 JSON-RPC NDJSON requests (`requests.jsonl`: `initialize` + `session/list`). |
