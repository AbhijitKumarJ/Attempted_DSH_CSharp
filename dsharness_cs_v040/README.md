# DSH (.NET 10 NativeAOT)

An independent attempt at porting concepts and selected features of **DeepSeek Harness (`dsh`)** to a reviewable, zero-reflection **.NET 10 NativeAOT** runtime (`Cordis.Net` + `Dsh.*`), compiled to a standalone stripped native binary (`artifacts/aot/dsh`).

> **Disclaimer & Attribution:** This repository is **not** a one-to-one parity port of upstream `dsh`, is not affiliated with or endorsed by DeepSeek, and we do **not** claim credit for any original design or architectural idea. Our C#/.NET port code is licensed under [MIT](LICENSE); upstream references and third-party libraries remain governed by their own licenses documented in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Design & Security Posture

- **Auditable native runtime:** Built with `Nullable=enable`, `TreatWarningsAsErrors=true`, `IsAotCompatible=true`, `EnableTrimAnalyzer=true`, `EnableAotAnalyzer=true`, and source-generated `System.Text.Json` contexts (`LosslessJson`) with reflection disabled (`JsonSerializerIsReflectionEnabledByDefault=false`).
- **Zero default telemetry or remote control:** No background analytics, diagnostic uploaders, session-log shippers, feedback endpoints, or remote configuration fetchers are included.
- **No implicit LLM provider defaults:** Default `sdk`, `sdk-minimal`, `acp`, and `headless` bundles ship with no provider adapter mounted and no hardcoded vendor URLs. Calling `initialize` or running a turn without an explicit provider fails loudly with an actionable error.
- **OS-level subprocess confinement:** Shell and Node PTC workers run under `Dsh.Sandbox.Local` (Linux `bwrap` + Landlock, macOS Seatbelt SBPL, Windows restricted-token ACL trampoline) with fail-closed `SANDBOX_UNAVAILABLE` semantics and `Dsh.Ptc.Runtime.Node` optional `disableNodeApi` VM lockdown.
- **Credential-safe HTTP transport:** Generic provider adapters enforce `AllowAutoRedirect = false`, per-frame SSE idle watchdogs, and explicit `baseUrl` validation.

## Quick Start & Explicit Provider Configuration

`DSH_HOME` must be set explicitly (the binary never silently reads `~/.dsh`).

### Generic OpenAI-Compatible Endpoints
Works with Ollama, vLLM, LM Studio, LiteLLM, or any Chat Completions (`/v1/chat/completions`) endpoint:

```bash
export DSH_HOME=/path/to/dsh-home
export OPENAI_BASE_URL=http://localhost:11434/v1
export OPENAI_API_KEY=your-key-if-required
artifacts/aot/dsh --profile sdk --provider openai
```

### Generic Anthropic-Compatible Endpoints
Works with any Anthropic Messages (`/v1/messages`) compatible endpoint:

```bash
export DSH_HOME=/path/to/dsh-home
export ANTHROPIC_BASE_URL=http://localhost:8080/v1
export ANTHROPIC_API_KEY=your-key-if-required
artifacts/aot/dsh --profile sdk --provider anthropic
```

### Explicit DeepSeek API Opt-In
DeepSeek is not mounted by default; enable it explicitly just like any other provider:

```bash
export DSH_HOME=/path/to/dsh-home
export DEEPSEEK_API_KEY=your-key
artifacts/aot/dsh --profile sdk --provider deepseek
```

You can also select a provider via `$DSH_PROVIDER` (`openai`, `anthropic`, `deepseek`) or via `--patch <file>`.

## Opt-In Patch Overlays

All default profiles remain minimal and deterministic. Pass `--patch <overlay>` (repeatable) to opt in to additional capabilities:

| Overlay | Purpose |
|---|---|
| `openai.patch.yml` | Mounts `@dsh/llm-openai-compatible` using `OPENAI_BASE_URL` / `OPENAI_API_KEY`. |
| `anthropic.patch.yml` | Mounts `@dsh/llm-anthropic-compatible` using `ANTHROPIC_BASE_URL` / `ANTHROPIC_API_KEY`. |
| `deepseek.patch.yml` | Mounts `@dsh/llm-deepseek-api-key` using `DEEPSEEK_API_KEY` (optional `DEEPSEEK_BASE_URL`). |
| `sqlite.patch.yml` | Disables default JSONL/Zstd row (`sessions`) and enables WAL SQLite persistence (`sessions-sqlite`). |
| `search.patch.yml` | Enables local SQLite FTS5 trigram session search (`session-search-sqlite`). |
| `context.patch.yml` | Enables `working-directory-context`, `progress-updates`, and `latest-reminder`. |
| `workspace-tools.patch.yml` | Enables `workspace`, `session-title`, `session-query`, `session-environment`, `tool-session-list`, and `tool-session-control`. |
| `presets.patch.yml` | Enables `agent-instructions`, `command-compact` (`/compact`), `skill-filesystem`, and `sdk-preset`. |
| `ptc.patch.yml` | Swaps native tool execution for out-of-process Programmatic Tool Calling (`run_code`). |
| `acp-subagent.patch.yml` | Enables external ACP subprocess subagent delegation (`subagent-acp`). |

## Excluded Upstream Packages (Technical Rationale)

To keep the runtime small, auditable, and free of unrequested outbound network traffic or proprietary account coupling, the following upstream packages are intentionally excluded:

| Package / Group | Technical Reason |
|---|---|
| `session-telemetry-otel`, `session-log-deepseek`, `host-environment`, `feedback` | Transmit diagnostics, host metadata, or session transcripts outside explicit user requests. |
| `remote-config` | Fetches control flags from a remote service at runtime instead of using local profile config. |
| `packages/account/*` (`deepseek-account`, `deepseek-auth`, `deepseek-chat-import`) | Proprietary hosted account, OAuth/login, and remote chat-import flows; users configure API keys explicitly instead. |
| `packages/connector/*` (`dingtalk`, `feishu`, `wecom`, `tencent-docs`, `tencent-meeting`, `cli-account`, `upstream-skills`) | Third-party messaging/SaaS/registry connectors outside the scope of a local coding-agent harness. |
| `vendor/im/*`, `packages/experimental/im*` | External IM bridge integrations requiring platform-specific webhooks and hosted credentials. |
| `packages/mcp/mcp-account` | Account-coupled MCP registry wrapper; standard stdio and Streamable HTTP MCP are supported directly via `Dsh.Acp.Server/Mcp`. |
| `speech-to-text-deepseek`, `text-to-speech-deepseek` | Vendor-specific cloud media endpoints unrelated to core text/tool agent execution. |
| `chokidar`, `fs-exec-host` | Replaced with pure local .NET filesystem discovery and symlink-confined checks. |

## Build, Test, and NativeAOT Publish

```bash
# Build all 78 projects with warnings treated as errors
dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true

# Run all 27 test assemblies
dotnet test Dsh.slnx --no-build

# Publish standalone stripped Linux x64 NativeAOT binary
dotnet publish src/Dsh.Cli/Dsh.Cli.csproj -c Release -r linux-x64 \
  -p:PublishAot=true -p:TreatWarningsAsErrors=true -o artifacts/aot

# Inspect composed profile config without starting a server
DSH_HOME=./dsh-home ./artifacts/aot/dsh --profile sdk --dump-config
```

Note: `Dsh.Sandbox.Local.Tests.RealBwrap_WriteOutsideWorkspaceDenied_InsideAllowed` executes real `bwrap` namespaces and requires running outside an outer container/bubblewrap sandbox that forbids nested user namespaces.

## Examples

Self-contained examples using the published `artifacts/aot/dsh` binary live under [examples/](examples/README.md). Every example sets `DSH_HOME` inside its own subdirectory (never creating `~/.dsh`), writes its composed configuration to `config.dump.yml`, and logs the exact command, redacted environment, and output to `run.log`. Live examples default to model `thinkingmachines/inkling-2-mini` and load secrets from `examples/.env` (gitignored).

## License & Third-Party Notices

- **Port code & additions:** [MIT License](LICENSE)
- **Upstream attributions & third-party library licenses:** [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
- **Architecture decisions:** [docs/architecture-decisions.md](docs/architecture-decisions.md) (`ADR-001` through `ADR-033`)
- **Guides & blog series:** [docs/blogs/](docs/blogs/8.md) (see [Blog 8](docs/blogs/8.md) and [Blog 9](docs/blogs/9.md) for the `v0.4.0-rc.1` additions and examples walkthrough)
